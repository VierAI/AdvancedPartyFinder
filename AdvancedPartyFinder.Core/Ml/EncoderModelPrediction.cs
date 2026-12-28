namespace AdvancedPartyFinder.Core.Ml;

/// <summary>
/// Cached multi-task prediction from the APF ONNX encoder for a single normalized PF description.
/// </summary>
public sealed record EncoderModelPrediction(
    bool IsVenue,
    float VenueProbability,
    IReadOnlyList<string> Tags,
    IReadOnlyList<DecodedSpan> Spans);

/// <summary>
/// Non-blocking provider interface allowing Core consolidation to consume cached ONNX predictions
/// (and enqueue uncached ads for background batch inference) without coupling Core to Dalamud.
/// </summary>
public interface IEncoderPredictionProvider
{
    bool IsEnabledAndReady { get; }
    EncoderModelPrediction? TryGetOrEnqueue(string normalizedDescription);
}
