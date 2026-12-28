using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace AdvancedPartyFinder.Core.Ml;

public sealed record RawEncoderOutput(
    EncodedInput Encoded,
    float VenueLogit,
    float[] TagLogits,
    int[] BioLabelIds,
    EncoderModelPrediction Prediction);

/// <summary>
/// Thread-safe ONNX Runtime wrapper for the trial-v3c INT8 MiniLM-L6 multi-task PF encoder.
/// </summary>
public sealed class ApfOnnxEncoder : IDisposable
{
    private readonly ApfWordPieceTokenizer tokenizer;
    private readonly InferenceSession session;
    private readonly float venueThreshold;
    private readonly string[] tagNames;
    private readonly float[] tagThresholds;
    private readonly string[] bioLabels;
    private readonly object inferLock = new();
    private bool disposed;

    public string SchemaVersion { get; }
    public int MaxSeqLen { get; }

    public ApfOnnxEncoder(string modelDir, int intraOpThreads = 2, int interOpThreads = 1)
    {
        var vocabPath = Path.Combine(modelDir, "vocab.txt");
        var labelsPath = Path.Combine(modelDir, "labels.json");
        var onnxPath = Path.Combine(modelDir, "apf_encoder.int8.onnx");

        if (!File.Exists(vocabPath))
            throw new FileNotFoundException("Encoder vocab.txt not found", vocabPath);
        if (!File.Exists(labelsPath))
            throw new FileNotFoundException("Encoder labels.json not found", labelsPath);
        if (!File.Exists(onnxPath))
            throw new FileNotFoundException("Encoder apf_encoder.int8.onnx not found", onnxPath);

        using var labelsDoc = JsonDocument.Parse(File.ReadAllText(labelsPath));
        var root = labelsDoc.RootElement;

        SchemaVersion = root.TryGetProperty("schema_version", out var sv)
            ? sv.GetString() ?? "apf-encoder-v1"
            : "apf-encoder-v1";
        MaxSeqLen = root.TryGetProperty("max_seq_len", out var msl) ? msl.GetInt32() : 128;
        venueThreshold = root.GetProperty("is_venue_threshold").GetSingle();
        tagNames = root.GetProperty("tags").EnumerateArray().Select(e => e.GetString()!).ToArray();
        tagThresholds = root.GetProperty("tag_threshold_array").EnumerateArray().Select(e => e.GetSingle()).ToArray();
        bioLabels = root.GetProperty("bio_labels").EnumerateArray().Select(e => e.GetString()!).ToArray();

        tokenizer = new ApfWordPieceTokenizer(vocabPath, MaxSeqLen);

        using var opts = new SessionOptions
        {
            IntraOpNumThreads = Math.Clamp(intraOpThreads, 1, 8),
            InterOpNumThreads = Math.Clamp(interOpThreads, 1, 2),
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        session = new InferenceSession(onnxPath, opts);
    }

    public EncoderModelPrediction PredictSingle(string normalizedText) =>
        PredictRaw(normalizedText).Prediction;

    public RawEncoderOutput PredictRaw(string normalizedText)
    {
        var text = normalizedText ?? string.Empty;
        var enc = tokenizer.Encode(text);
        var seqLen = enc.InputIds.Length;

        var idTensor = new DenseTensor<long>(enc.InputIds, [1, seqLen]);
        var maskTensor = new DenseTensor<long>(enc.AttentionMask, [1, seqLen]);

        lock (inferLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var results = session.Run([
                NamedOnnxValue.CreateFromTensor("input_ids", idTensor),
                NamedOnnxValue.CreateFromTensor("attention_mask", maskTensor),
            ]);

            var vOut = results.First(x => x.Name == "is_venue_logit").AsTensor<float>();
            var tOut = results.First(x => x.Name == "tag_logits").AsTensor<float>();
            var bOut = results.First(x => x.Name == "bio_logits").AsTensor<float>();

            var venueLogit = vOut[0, 0];
            var venueProb = Sigmoid(venueLogit);
            var isVenue = venueProb >= venueThreshold;

            var tagLogits = new float[tagNames.Length];
            var predictedTags = new List<string>(8);
            for (var j = 0; j < tagNames.Length; j++)
            {
                var lv = tOut[0, j];
                tagLogits[j] = lv;
                if (Sigmoid(lv) >= tagThresholds[j])
                    predictedTags.Add(tagNames[j]);
            }

            var bioIds = new int[seqLen];
            var numBio = bioLabels.Length;
            for (var s = 0; s < seqLen; s++)
            {
                var best = 0;
                var bestVal = bOut[0, s, 0];
                for (var k = 1; k < numBio; k++)
                {
                    var v = bOut[0, s, k];
                    if (v > bestVal)
                    {
                        bestVal = v;
                        best = k;
                    }
                }

                bioIds[s] = best;
            }

            var spans = ApfWordPieceTokenizer.DecodeBioSpans(text, bioIds, enc.Offsets, bioLabels);
            var pred = new EncoderModelPrediction(isVenue, venueProb, predictedTags, spans);
            return new RawEncoderOutput(enc, venueLogit, tagLogits, bioIds, pred);
        }
    }

    public EncoderModelPrediction[] PredictBatch(IReadOnlyList<string> normalizedTexts)
    {
        var count = normalizedTexts.Count;
        if (count == 0)
            return [];

        if (count == 1)
            return [PredictSingle(normalizedTexts[0])];

        var encoded = new EncodedInput[count];
        var maxLen = 0;
        for (var i = 0; i < count; i++)
        {
            encoded[i] = tokenizer.Encode(normalizedTexts[i] ?? string.Empty);
            if (encoded[i].InputIds.Length > maxLen)
                maxLen = encoded[i].InputIds.Length;
        }

        var ids = new long[count * maxLen];
        var mask = new long[count * maxLen];
        for (var i = 0; i < count; i++)
        {
            var e = encoded[i];
            Array.Copy(e.InputIds, 0, ids, i * maxLen, e.InputIds.Length);
            Array.Copy(e.AttentionMask, 0, mask, i * maxLen, e.AttentionMask.Length);
        }

        var idTensor = new DenseTensor<long>(ids, [count, maxLen]);
        var maskTensor = new DenseTensor<long>(mask, [count, maxLen]);

        lock (inferLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var results = session.Run([
                NamedOnnxValue.CreateFromTensor("input_ids", idTensor),
                NamedOnnxValue.CreateFromTensor("attention_mask", maskTensor),
            ]);

            var vOut = results.First(x => x.Name == "is_venue_logit").AsTensor<float>();
            var tOut = results.First(x => x.Name == "tag_logits").AsTensor<float>();
            var bOut = results.First(x => x.Name == "bio_logits").AsTensor<float>();

            var numBio = bioLabels.Length;
            var output = new EncoderModelPrediction[count];

            for (var i = 0; i < count; i++)
            {
                var venueProb = Sigmoid(vOut[i, 0]);
                var isVenue = venueProb >= venueThreshold;

                var predictedTags = new List<string>(8);
                for (var j = 0; j < tagNames.Length; j++)
                {
                    if (Sigmoid(tOut[i, j]) >= tagThresholds[j])
                        predictedTags.Add(tagNames[j]);
                }

                var seqLen = encoded[i].InputIds.Length;
                var bioIds = new int[seqLen];
                for (var s = 0; s < seqLen; s++)
                {
                    var best = 0;
                    var bestVal = bOut[i, s, 0];
                    for (var k = 1; k < numBio; k++)
                    {
                        var v = bOut[i, s, k];
                        if (v > bestVal)
                        {
                            bestVal = v;
                            best = k;
                        }
                    }

                    bioIds[s] = best;
                }

                var spans = ApfWordPieceTokenizer.DecodeBioSpans(normalizedTexts[i] ?? string.Empty, bioIds, encoded[i].Offsets, bioLabels);
                output[i] = new EncoderModelPrediction(isVenue, venueProb, predictedTags, spans);
            }

            return output;
        }
    }

    private static float Sigmoid(float x) => 1f / (1f + MathF.Exp(-Math.Clamp(x, -40f, 40f)));

    public void Dispose()
    {
        lock (inferLock)
        {
            if (disposed)
                return;

            disposed = true;
            session.Dispose();
        }
    }
}
