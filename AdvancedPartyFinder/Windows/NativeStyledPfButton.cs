using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.GameFonts;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using AdvancedPartyFinder.Services;

namespace AdvancedPartyFinder.Windows;

/// <summary>
/// Renders a zero-crash native-styled dark-gray rounded pill button ("Adv PF")
/// using FFXIV's own ButtonA.tex nine-slice and native Axis game font, anchored
/// dynamically just left of AddonLookingForGroup.RefreshResultsButton without
/// mutating any native Atk nodes.
/// </summary>
public sealed unsafe class NativeStyledPfButton : Window, IDisposable
{
    private const float PillWidth = 100f;
    private const float PillHeight = 28f;
    private const float GapLeftOfRefresh = 8f;
    private const float VerticalAlignNudge = 1f;
    private const float NativeAxisBasePx = 18f;
    private const string Label = "Adv PF";
    private const string ButtonTexturePath = "ui/uld/ButtonA.tex";

    private readonly IGameGui gameGui;
    private readonly IFontAtlas fontAtlas;
    private readonly PartyFinderScanner scanner;
    private readonly Configuration config;
    private readonly Action toggleMainWindow;
    private readonly ISharedImmediateTexture buttonTexture;

    private IFontHandle? axisFont;
    private float axisFontAtlasPx = -1f;
    private Vector2 lastPos;
    private Vector2 lastSize = new(PillWidth, PillHeight);
    private float lastScale = 1f;
    private bool lastDrawnVisible;
    private bool lastTextureReady;

    public NativeStyledPfButton(
        IGameGui gameGui,
        ITextureProvider textureProvider,
        IFontAtlas fontAtlas,
        PartyFinderScanner scanner,
        Configuration config,
        Action toggleMainWindow)
        : base(
            "##AdvancedPartyFinder_NativeStyledPfButton",
            ImGuiWindowFlags.NoDecoration
            | ImGuiWindowFlags.NoSavedSettings
            | ImGuiWindowFlags.NoFocusOnAppearing
            | ImGuiWindowFlags.NoNav
            | ImGuiWindowFlags.NoBringToFrontOnFocus
            | ImGuiWindowFlags.NoBackground
            | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoScrollbar
            | ImGuiWindowFlags.NoScrollWithMouse)
    {
        this.gameGui = gameGui;
        this.fontAtlas = fontAtlas;
        this.scanner = scanner;
        this.config = config;
        this.toggleMainWindow = toggleMainWindow;
        this.buttonTexture = textureProvider.GetFromGame(ButtonTexturePath);

        IsOpen = true;
        RespectCloseHotkey = false;
        DisableWindowSounds = true;
    }

    public void Dispose()
    {
        axisFont?.Dispose();
        axisFont = null;
    }

    public string GetDiagnosticsSummary() =>
        $"visible={lastDrawnVisible}, pos=({lastPos.X:0.0},{lastPos.Y:0.0}), size=({lastSize.X:0.0}x{lastSize.Y:0.0}), scale={lastScale:0.00}, texReady={lastTextureReady}, axisFont={axisFont?.Available ?? false} ({axisFontAtlasPx:0.0}px)";

    public override bool DrawConditions()
    {
        if (!config.ShowAdvPfButtonOnNativePf || scanner.IsHidingNativeWindow)
        {
            lastDrawnVisible = false;
            return false;
        }

        var addonPtr = gameGui.GetAddonByName("LookingForGroup");
        if (addonPtr.IsNull)
        {
            lastDrawnVisible = false;
            return false;
        }

        var addon = (AtkUnitBase*)addonPtr.Address;
        if (addon == null || !addon->IsVisible || !addon->IsReady)
        {
            lastDrawnVisible = false;
            return false;
        }

        if (!TryComputeButtonScreenRect(addon, out var pos, out var size, out var scale))
        {
            lastDrawnVisible = false;
            return false;
        }

        lastPos = pos;
        lastSize = size;
        lastScale = scale;
        lastDrawnVisible = true;
        return true;
    }

    public override void PreDraw()
    {
        ImGui.SetNextWindowViewport(ImGui.GetMainViewport().ID);
        ImGui.SetNextWindowPos(lastPos, ImGuiCond.Always);
        ImGui.SetNextWindowSize(lastSize, ImGuiCond.Always);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, Vector2.One);
    }

    public override void PostDraw()
    {
        ImGui.PopStyleVar(3);
    }

    public override void Draw()
    {
        var cursor = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton("##AdvPfNativePill", lastSize);
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();

        var drawList = ImGui.GetWindowDrawList();
        var pMin = cursor;
        var pMax = cursor + lastSize;

        if (buttonTexture.TryGetWrap(out var wrap, out _) && wrap != null && wrap.Width > 0 && wrap.Height > 0)
        {
            lastTextureReady = true;
            var tint = active ? 0xFFC4C4C4u : hovered ? 0xFFFFFFFFu : 0xFFE4E4E4u;
            DrawNineSlicePill(drawList, wrap, pMin, pMax, lastSize, lastScale, tint);
        }
        else
        {
            lastTextureReady = false;
            var bg = active ? 0xF0202020u : hovered ? 0xF23C3C3Cu : 0xEB2C2C2Cu;
            var rounding = 12f * lastScale;
            drawList.AddRectFilled(pMin, pMax, bg, rounding);
            drawList.AddRect(pMin, pMax, 0xFF6A6A6Au, rounding, ImDrawFlags.None, MathF.Max(1f, lastScale));
        }

        EnsureAxisFont(lastScale);
        using (axisFont?.Push())
        {
            var textSize = ImGui.CalcTextSize(Label);
            var textPos = new Vector2(
                MathF.Round(pMin.X + ((lastSize.X - textSize.X) * 0.5f)),
                MathF.Round(pMin.Y + ((lastSize.Y - textSize.Y) * 0.5f) - (2.5f * lastScale)));

            var shadowOffset = MathF.Max(1f, MathF.Round(1f * lastScale));
            drawList.AddText(new Vector2(textPos.X + shadowOffset, textPos.Y + shadowOffset), 0xD8101010u, Label);
            drawList.AddText(textPos, 0xFFF5F5F5u, Label);
        }

        if (hovered)
            ImGui.SetTooltip("Open Advanced Party Finder (/apf)");

        if (clicked)
            toggleMainWindow();
    }

    private bool TryComputeButtonScreenRect(
        AtkUnitBase* addon,
        out Vector2 pos,
        out Vector2 size,
        out float scale)
    {
        pos = Vector2.Zero;
        size = Vector2.Zero;
        scale = 1f;

        var lfg = (AddonLookingForGroup*)addon;
        var refreshBtn = lfg->RefreshResultsButton;
        if (refreshBtn == null || refreshBtn->OwnerNode == null)
            return false;

        var root = addon->RootNode;
        if (root == null || !root->IsVisible())
            return false;

        var cur = &refreshBtn->OwnerNode->AtkResNode;
        var refW = cur->Width * cur->ScaleX;
        var refH = cur->Height * cur->ScaleY;
        var refX = 0f;
        var refY = 0f;

        for (var i = 0; i < 32 && cur != null && cur != root; i++)
        {
            if (!cur->IsVisible())
                return false;

            refX += cur->X;
            refY += cur->Y;
            cur = cur->ParentNode;
        }

        scale = addon->Scale <= 0.01f ? 1f : addon->Scale;
        EnsureAxisFont(scale);

        Vector2 textSize;
        using (axisFont?.Push())
        {
            textSize = ImGui.CalcTextSize(Label);
        }

        var minLabelWidth = textSize.X + (24f * scale);
        var scaledW = MathF.Round(MathF.Max(PillWidth * scale, minLabelWidth));
        var scaledH = MathF.Round(PillHeight * scale);
        size = new Vector2(scaledW, scaledH);

        var localW = scaledW / scale;
        var localH = scaledH / scale;
        var localX = refX - localW - GapLeftOfRefresh + config.AdvPfButtonOffsetX;
        var localY = refY + ((refH - localH) * 0.5f) + VerticalAlignNudge + config.AdvPfButtonOffsetY;

        var gamePos = new Vector2(
            addon->X + (localX * scale),
            addon->Y + (localY * scale));

        if (IsOccludedByForegroundAddon(addon, gamePos, size))
            return false;

        pos = ImGui.GetMainViewport().Pos + gamePos;
        return true;
    }

    private void EnsureAxisFont(float addonScale)
    {
        var globalScale = MathF.Max(0.5f, ImGuiHelpers.GlobalScale);
        var desiredScreenPx = MathF.Max(14f, MathF.Round(NativeAxisBasePx * addonScale));
        var atlasPx = MathF.Round(Math.Clamp(desiredScreenPx / globalScale, 10f, 72f) * 2f) * 0.5f;

        if (axisFont != null && MathF.Abs(atlasPx - axisFontAtlasPx) < 0.25f)
            return;

        axisFont?.Dispose();
        axisFont = fontAtlas.NewGameFontHandle(new GameFontStyle(GameFontFamily.Axis, atlasPx));
        axisFontAtlasPx = atlasPx;
    }

    private static bool IsOccludedByForegroundAddon(AtkUnitBase* lfgAddon, Vector2 pillGamePos, Vector2 pillSize)
    {
        if (lfgAddon->NumBlockingAddons > 0)
            return true;

        var manager = RaptureAtkUnitManager.Instance();
        if (manager == null)
            return false;

        ref var focusedList = ref manager->FocusedUnitsList;
        var count = Math.Min((int)focusedList.Count, focusedList.Entries.Length);
        var lfgIndex = -1;
        for (var i = 0; i < count; i++)
        {
            if (focusedList.Entries[i].Value == lfgAddon)
            {
                lfgIndex = i;
                break;
            }
        }

        if (lfgIndex < 0)
            return false;

        var pillRight = pillGamePos.X + pillSize.X;
        var pillBottom = pillGamePos.Y + pillSize.Y;

        for (var i = lfgIndex + 1; i < count; i++)
        {
            var other = focusedList.Entries[i].Value;
            if (other == null || other == lfgAddon || !other->IsVisible || other->RootNode == null)
                continue;

            var otherScale = other->Scale <= 0.01f ? 1f : other->Scale;
            var otherW = other->RootNode->Width * otherScale;
            var otherH = other->RootNode->Height * otherScale;
            if (otherW <= 1f || otherH <= 1f)
                continue;

            var otherLeft = (float)other->X;
            var otherTop = (float)other->Y;
            var otherRight = otherLeft + otherW;
            var otherBottom = otherTop + otherH;

            if (pillGamePos.X < otherRight &&
                pillRight > otherLeft &&
                pillGamePos.Y < otherBottom &&
                pillBottom > otherTop)
            {
                return true;
            }
        }

        return false;
    }

    private static void DrawNineSlicePill(
        ImDrawListPtr drawList,
        Dalamud.Interface.Textures.TextureWraps.IDalamudTextureWrap wrap,
        Vector2 pMin,
        Vector2 pMax,
        Vector2 size,
        float scale,
        uint tint)
    {
        var texW = (float)wrap.Width;
        var texH = (float)wrap.Height;

        // ButtonA.tex is a power-of-two ULD atlas (128x64 SD / 256x128 HR1) whose top-left pill part is 100x28 (200x56 HR1).
        var isHr = texW >= 180f;
        var unitScale = isHr ? 2f : 1f;
        var srcW = MathF.Min(100f * unitScale, texW);
        var srcH = MathF.Min(28f * unitScale, texH);
        var uvMaxX = srcW / texW;
        var uvMaxY = srcH / texH;

        var uvCapX = MathF.Min(0.45f * uvMaxX, (14f * unitScale) / texW);
        var uvL = uvCapX;
        var uvR = MathF.Max(uvL, uvMaxX - uvCapX);

        var uvCapY = MathF.Min(0.45f * uvMaxY, (10f * unitScale) / texH);
        var uvT = uvCapY;
        var uvB = MathF.Max(uvT, uvMaxY - uvCapY);

        var pxL = MathF.Min(size.X * 0.45f, 14f * scale);
        var pxR = pxL;
        var pxT = MathF.Min(size.Y * 0.45f, 10f * scale);
        var pxB = pxT;

        var x0 = pMin.X;
        var x1 = pMin.X + pxL;
        var x2 = pMax.X - pxR;
        var x3 = pMax.X;

        var y0 = pMin.Y;
        var y1 = pMin.Y + pxT;
        var y2 = pMax.Y - pxB;
        var y3 = pMax.Y;

        Span<float> xs = [x0, x1, x2, x3];
        Span<float> ys = [y0, y1, y2, y3];
        Span<float> us = [0f, uvL, uvR, uvMaxX];
        Span<float> vs = [0f, uvT, uvB, uvMaxY];

        var handle = wrap.Handle;
        for (var row = 0; row < 3; row++)
        {
            for (var col = 0; col < 3; col++)
            {
                drawList.AddImage(
                    handle,
                    new Vector2(xs[col], ys[row]),
                    new Vector2(xs[col + 1], ys[row + 1]),
                    new Vector2(us[col], vs[row]),
                    new Vector2(us[col + 1], vs[row + 1]),
                    tint);
            }
        }
    }
}
