using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DiscImageStudio.Automation;
using DiscImageStudio.Core;
using DiscImageStudio.ViewModels;

namespace DiscImageStudio.Services;

/// <summary>
/// Live WPF desktop GUI automation bridge. Extends <see cref="WindowsBurnAutomationBridge"/> with
/// real-time control of every workspace, layer, tone parameter, disc geometry field, log console,
/// toast notifications, settings, and live window screenshot capture.
/// </summary>
internal sealed class GuiAutomationBridge : WindowsBurnAutomationBridge
{
    private readonly MainWindow _window;
    private readonly ShellViewModel _shell;
    private readonly Func<AppSettings> _getSettings;
    private readonly Action<AppSettings> _applySettings;

    public GuiAutomationBridge(
        MainWindow window,
        ShellViewModel shell,
        Func<AppSettings> getSettings,
        Action<AppSettings> applySettings)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
        _getSettings = getSettings ?? throw new ArgumentNullException(nameof(getSettings));
        _applySettings = applySettings ?? throw new ArgumentNullException(nameof(applySettings));
    }

    public override string ModeName => "windows-live-gui";

    public override IReadOnlyList<string> Capabilities =>
    [
        .. base.Capabilities,
        "live-gui-navigation",
        "live-gui-design-layers",
        "live-gui-tone-and-geometry",
        "live-gui-screenshots",
        "live-gui-settings",
    ];

    public override void RegisterTools(AutomationToolRegistry registry)
    {
        base.RegisterTools(registry);

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_get_state",
            "gui",
            "Returns the complete live state of the running Disc Image Studio desktop window: active workspace, open project, layers, geometry, tone, outputs, busy/job state, and settings.",
            AutomationJson.Schema(),
            async (_, _) => AutomationToolResult.Ok(await OnUiAsync(CaptureStateSnapshot).ConfigureAwait(false))));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_navigate",
            "gui",
            "Switches the active workspace tab in the running desktop GUI.",
            AutomationJson.Schema(
                p => p["workspace"] = AutomationJson.Prop(
                    "string",
                    "Target workspace tab.",
                    ["Home", "Design", "Preview", "Export", "Burn", "Calibration", "CalibrationBurn"]),
                "workspace"),
            async (args, _) =>
            {
                Workspace target = Enum.Parse<Workspace>(AutomationJson.RequireString(args, "workspace"), ignoreCase: true);
                Workspace actual = await OnUiAsync(() =>
                {
                    _shell.NavigateTo(target);
                    return _shell.CurrentWorkspace;
                }).ConfigureAwait(false);
                return AutomationToolResult.Ok(new { navigatedTo = actual.ToString() });
            }));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_open_project",
            "gui",
            "Opens an existing .discproj file directly in the running desktop GUI.",
            AutomationJson.Schema(p => p["path"] = AutomationJson.Prop("string", "Path to .discproj file."), "path"),
            async (args, _) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                await OnUiTaskAsync(() => _shell.OpenProjectFromAsync(path)).ConfigureAwait(false);
                return AutomationToolResult.Ok(await OnUiAsync(CaptureStateSnapshot).ConfigureAwait(false));
            }));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_save_project",
            "gui",
            "Saves the currently open project in the running desktop GUI.",
            AutomationJson.Schema(),
            async (_, _) =>
            {
                await OnUiTaskAsync(() => _shell.SaveProjectAsync()).ConfigureAwait(false);
                return AutomationToolResult.Ok(new { saved = true, projectPath = await OnUiAsync(() => _shell.ProjectFilePath).ConfigureAwait(false) });
            }));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_import_images",
            "gui",
            "Imports one or more image/SVG files onto the Design canvas of the currently open project in the live GUI.",
            AutomationJson.Schema(
                p => p["paths"] = AutomationJson.ArrayProp("string", "List of absolute image or SVG file paths to import."),
                "paths"),
            async (args, _) =>
            {
                List<string> paths = AutomationJson.GetStringList(args, "paths") ?? [];
                if (paths.Count == 0)
                {
                    throw new ArgumentException("At least one image path is required.");
                }

                string[] fullPaths = paths.Select(Path.GetFullPath).ToArray();
                await OnUiTaskAsync(() => _shell.Design.ImportImagesAsync(fullPaths)).ConfigureAwait(false);
                return AutomationToolResult.Ok(new { imported = fullPaths, layers = await OnUiAsync(CaptureLayers).ConfigureAwait(false) });
            }));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_layers_list",
            "gui",
            "Lists all layers currently on the Design canvas in the live GUI.",
            AutomationJson.Schema(),
            async (_, _) => AutomationToolResult.Ok(new { layers = await OnUiAsync(CaptureLayers).ConfigureAwait(false) })));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_layer_update",
            "gui",
            "Updates a layer's transform (translateXMm, translateYMm, rotationDeg, scale), visibility, or name live on the Design canvas.",
            AutomationJson.Schema(
                p =>
                {
                    p["layerId"] = AutomationJson.Prop("string", "Layer ID from gui_layers_list.");
                    p["name"] = AutomationJson.Prop("string", "New layer name.");
                    p["visible"] = AutomationJson.Prop("boolean", "Visibility flag.");
                    p["translateXMm"] = AutomationJson.Prop("number", "Horizontal offset in mm.");
                    p["translateYMm"] = AutomationJson.Prop("number", "Vertical offset in mm.");
                    p["rotationDeg"] = AutomationJson.Prop("number", "Clockwise rotation in degrees.");
                    p["scale"] = AutomationJson.Prop("number", "Scale multiplier (>0).");
                },
                "layerId"),
            async (args, _) =>
            {
                string layerId = AutomationJson.RequireString(args, "layerId");
                object? updated = await OnUiAsync<object?>(() =>
                {
                    DesignLayerViewModel? layer = _shell.Design.Layers.FirstOrDefault(l => l.Id.Equals(layerId, StringComparison.OrdinalIgnoreCase));
                    if (layer is null)
                    {
                        return null;
                    }

                    if (AutomationJson.GetString(args, "name") is { } name) layer.Name = name;
                    if (AutomationJson.GetBool(args, "visible") is { } vis) layer.IsVisible = vis;
                    if (AutomationJson.GetDouble(args, "translateXMm") is { } tx) layer.TranslateXMm = tx;
                    if (AutomationJson.GetDouble(args, "translateYMm") is { } ty) layer.TranslateYMm = ty;
                    if (AutomationJson.GetDouble(args, "rotationDeg") is { } rot) layer.RotationDeg = rot;
                    if (AutomationJson.GetDouble(args, "scale") is { } sc && sc > 0) layer.Scale = sc;
                    _shell.Design.ScheduleComposite();
                    return LayerDto(layer);
                }).ConfigureAwait(false);

                return updated is null
                    ? AutomationToolResult.Fail($"Layer '{layerId}' not found on live canvas.", "layer_not_found")
                    : AutomationToolResult.Ok(new { layer = updated });
            }));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_layer_reorder",
            "gui",
            "Moves a layer to a new 0-based index live on the Design canvas.",
            AutomationJson.Schema(
                p =>
                {
                    p["layerId"] = AutomationJson.Prop("string", "Layer ID.");
                    p["targetIndex"] = AutomationJson.Prop("integer", "Target 0-based index.");
                },
                "layerId", "targetIndex"),
            async (args, _) =>
            {
                string layerId = AutomationJson.RequireString(args, "layerId");
                int targetIndex = AutomationJson.GetInt(args, "targetIndex") ?? 0;
                bool ok = await OnUiAsync(() =>
                {
                    DesignLayerViewModel? layer = _shell.Design.Layers.FirstOrDefault(l => l.Id.Equals(layerId, StringComparison.OrdinalIgnoreCase));
                    if (layer is null) return false;
                    _shell.Design.MoveLayer(layer, Math.Clamp(targetIndex, 0, Math.Max(0, _shell.Design.Layers.Count - 1)));
                    return true;
                }).ConfigureAwait(false);

                return ok
                    ? AutomationToolResult.Ok(new { layers = await OnUiAsync(CaptureLayers).ConfigureAwait(false) })
                    : AutomationToolResult.Fail($"Layer '{layerId}' not found.", "layer_not_found");
            }));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_layer_delete",
            "gui",
            "Deletes a layer by ID from the live Design canvas.",
            AutomationJson.Schema(p => p["layerId"] = AutomationJson.Prop("string", "Layer ID."), "layerId"),
            async (args, _) =>
            {
                string layerId = AutomationJson.RequireString(args, "layerId");
                bool removed = await OnUiAsync(() =>
                {
                    DesignLayerViewModel? layer = _shell.Design.Layers.FirstOrDefault(l => l.Id.Equals(layerId, StringComparison.OrdinalIgnoreCase));
                    if (layer is null) return false;
                    _shell.Design.Layers.Remove(layer);
                    _shell.Design.ScheduleComposite();
                    return true;
                }).ConfigureAwait(false);

                return removed
                    ? AutomationToolResult.Ok(new { removed = true, layers = await OnUiAsync(CaptureLayers).ConfigureAwait(false) })
                    : AutomationToolResult.Fail($"Layer '{layerId}' not found.", "layer_not_found");
            }));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_layers_clear",
            "gui",
            "Clears all layers from the live Design canvas.",
            AutomationJson.Schema(),
            async (_, _) =>
            {
                await OnUiAsync(() =>
                {
                    _shell.Design.ClearLayers();
                    return true;
                }).ConfigureAwait(false);
                return AutomationToolResult.Ok(new { cleared = true });
            }));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_set_tone",
            "gui",
            "Updates tone mapping controls (ditherStrength, levels, brightness, srgbLinearization) live in the desktop GUI.",
            AutomationJson.Schema(p =>
            {
                p["ditherStrength"] = AutomationJson.Prop("number", "Dither strength 0..1.");
                p["levels"] = AutomationJson.Prop("integer", "Tone levels: 2 or 4 (CD only).");
                p["brightness"] = AutomationJson.Prop("number", "Brightness offset -64..64.");
                p["srgbLinearization"] = AutomationJson.Prop("boolean", "Enable sRGB linearization.");
            }),
            async (args, _) =>
            {
                ToneProfile tone = await OnUiAsync(() =>
                {
                    if (AutomationJson.GetDouble(args, "ditherStrength") is { } d) _shell.State.ToneDitherStrength = Math.Clamp(d, 0, 1);
                    if (AutomationJson.GetInt(args, "levels") is { } l) _shell.State.ToneLevels = l == 4 ? 4 : 2;
                    if (AutomationJson.GetDouble(args, "brightness") is { } b) _shell.State.ToneBrightness = Math.Clamp(b, -64, 64);
                    if (AutomationJson.GetBool(args, "srgbLinearization") is { } g) _shell.State.ToneSrgbLinearization = g;
                    return _shell.State.Tone;
                }).ConfigureAwait(false);
                return AutomationToolResult.Ok(new { tone });
            }));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_set_geometry",
            "gui",
            "Updates disc geometry fields (innerRadiusMm, outerRadiusMm, sectors, usableSectors, pitch coefficients) for the active project family in the live GUI.",
            AutomationJson.Schema(p =>
            {
                p["family"] = AutomationJson.Prop("string", "Target family (defaults to active project family).", ["cd", "dvd", "bd"]);
                p["innerRadiusMm"] = AutomationJson.Prop("number", "Inner radius in mm.");
                p["outerRadiusMm"] = AutomationJson.Prop("number", "Outer radius in mm.");
                p["sectors"] = AutomationJson.Prop("integer", "Total geometry sectors.");
                p["usableSectors"] = AutomationJson.Prop("integer", "Optional usable sectors.");
                p["pitchLinear"] = AutomationJson.Prop("number", "Linear pitch coefficient.");
                p["pitchQuadratic"] = AutomationJson.Prop("number", "Quadratic pitch coefficient.");
                p["pitchCubic"] = AutomationJson.Prop("number", "Cubic pitch coefficient.");
            }),
            async (args, _) =>
            {
                object snapshot = await OnUiAsync(() =>
                {
                    string fam = (AutomationJson.GetString(args, "family") ?? _shell.CurrentProject?.DiscFamily ?? "dvd").ToLowerInvariant();
                    DiscParametersState st = _shell.State;
                    if (fam == "cd")
                    {
                        if (AutomationJson.GetDouble(args, "innerRadiusMm") is { } r0) st.CdInnerRadius = Fmt(r0);
                        if (AutomationJson.GetDouble(args, "outerRadiusMm") is { } r1) st.CdOuterRadius = Fmt(r1);
                        if (AutomationJson.GetLong(args, "sectors") is { } sec) st.CdSectors = sec.ToString(CultureInfo.InvariantCulture);
                        if (AutomationJson.GetLong(args, "usableSectors") is { } us) st.CdUsableSectors = us > 0 ? us.ToString(CultureInfo.InvariantCulture) : string.Empty;
                        if (AutomationJson.GetDouble(args, "pitchLinear") is { } p1) st.CdPitchLinear = Fmt(p1);
                        if (AutomationJson.GetDouble(args, "pitchQuadratic") is { } p2) st.CdPitchQuadratic = Fmt(p2);
                        if (AutomationJson.GetDouble(args, "pitchCubic") is { } p3) st.CdPitchCubic = Fmt(p3);
                    }
                    else if (fam == "bd")
                    {
                        if (AutomationJson.GetDouble(args, "innerRadiusMm") is { } r0) st.BdInnerRadius = Fmt(r0);
                        if (AutomationJson.GetDouble(args, "outerRadiusMm") is { } r1) st.BdOuterRadius = Fmt(r1);
                        if (AutomationJson.GetLong(args, "sectors") is { } sec) st.BdTotalSectors = sec.ToString(CultureInfo.InvariantCulture);
                        if (AutomationJson.GetLong(args, "usableSectors") is { } us) st.BdUsableSectors = us > 0 ? us.ToString(CultureInfo.InvariantCulture) : string.Empty;
                        if (AutomationJson.GetDouble(args, "pitchLinear") is { } p1) st.BdPitchLinear = Fmt(p1);
                        if (AutomationJson.GetDouble(args, "pitchQuadratic") is { } p2) st.BdPitchQuadratic = Fmt(p2);
                        if (AutomationJson.GetDouble(args, "pitchCubic") is { } p3) st.BdPitchCubic = Fmt(p3);
                    }
                    else
                    {
                        if (AutomationJson.GetDouble(args, "innerRadiusMm") is { } r0) st.DvdInnerRadius = Fmt(r0);
                        if (AutomationJson.GetDouble(args, "outerRadiusMm") is { } r1) st.DvdOuterRadius = Fmt(r1);
                        if (AutomationJson.GetLong(args, "sectors") is { } sec) st.DvdTotalSectors = sec.ToString(CultureInfo.InvariantCulture);
                        if (AutomationJson.GetLong(args, "usableSectors") is { } us) st.DvdUsableSectors = us > 0 ? us.ToString(CultureInfo.InvariantCulture) : string.Empty;
                        if (AutomationJson.GetDouble(args, "pitchLinear") is { } p1) st.DvdPitchLinear = Fmt(p1);
                        if (AutomationJson.GetDouble(args, "pitchQuadratic") is { } p2) st.DvdPitchQuadratic = Fmt(p2);
                        if (AutomationJson.GetDouble(args, "pitchCubic") is { } p3) st.DvdPitchCubic = Fmt(p3);
                    }

                    _shell.Design.RefreshGeometry();
                    return CaptureStateSnapshot();
                }).ConfigureAwait(false);
                return AutomationToolResult.Ok(snapshot);
            }));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_set_outputs",
            "gui",
            "Updates output path, data directory, volume label, RGBK color mode, interleave, read compatibility, and Blu-ray diffraction switches in the live GUI.",
            AutomationJson.Schema(p =>
            {
                p["family"] = AutomationJson.Prop("string", "Target family (defaults to active project family).", ["cd", "dvd", "bd"]);
                p["outputPath"] = AutomationJson.Prop("string", "Output file path.");
                p["dataDirectory"] = AutomationJson.Prop("string", "Hybrid data folder path.");
                p["volumeLabel"] = AutomationJson.Prop("string", "Volume label.");
                p["filesAtOuterRing"] = AutomationJson.Prop("boolean", "Place data files at outer ring.");
                p["outerRingBleed"] = AutomationJson.Prop("boolean", "Enable outer ring bleed.");
                p["writeCue"] = AutomationJson.Prop("boolean", "CD: write CUE sheet.");
                p["interleave"] = AutomationJson.Prop("boolean", "CD: delay interleave.");
                p["cdUseRgbk"] = AutomationJson.Prop("boolean", "CD: RGBK color mode.");
                p["dvdUseRgbk"] = AutomationJson.Prop("boolean", "DVD: RGBK color mode.");
                p["dvdReadCompatibility"] = AutomationJson.Prop("boolean", "DVD: read/write compatibility.");
                p["dvdReadCompatibilityMode"] = AutomationJson.Prop("string", "DVD compatibility mode ('1', '2', '3').");
                p["bdInvertMapping"] = AutomationJson.Prop("boolean", "BD: invert 3T/6T mapping.");
                p["bdUseDiffraction"] = AutomationJson.Prop("boolean", "BD: color diffraction mode.");
            }),
            async (args, _) =>
            {
                object snapshot = await OnUiAsync(() =>
                {
                    string fam = (AutomationJson.GetString(args, "family") ?? _shell.CurrentProject?.DiscFamily ?? "dvd").ToLowerInvariant();
                    DiscParametersState st = _shell.State;
                    if (fam == "cd")
                    {
                        if (AutomationJson.GetString(args, "outputPath") is { } o) st.CdOutputPath = o;
                        if (AutomationJson.GetString(args, "dataDirectory") is { } d) st.CdDataDirectory = d;
                        if (AutomationJson.GetString(args, "volumeLabel") is { } v) st.CdVolumeLabel = v;
                        if (AutomationJson.GetBool(args, "filesAtOuterRing") is { } fo) st.CdFilesAtOuterRing = fo;
                        if (AutomationJson.GetBool(args, "outerRingBleed") is { } ob) st.CdOuterRingBleed = ob;
                        if (AutomationJson.GetBool(args, "writeCue") is { } c) st.CdWriteCue = c;
                        if (AutomationJson.GetBool(args, "interleave") is { } i) st.CdInterleave = i;
                        if (AutomationJson.GetBool(args, "cdUseRgbk") is { } r) st.CdUseRgbk = r;
                    }
                    else if (fam == "bd")
                    {
                        if (AutomationJson.GetString(args, "outputPath") is { } o) st.BdOutputPath = o;
                        if (AutomationJson.GetString(args, "dataDirectory") is { } d) st.BdDataDirectory = d;
                        if (AutomationJson.GetString(args, "volumeLabel") is { } v) st.BdVolumeLabel = v;
                        if (AutomationJson.GetBool(args, "filesAtOuterRing") is { } fo) st.BdFilesAtOuterRing = fo;
                        if (AutomationJson.GetBool(args, "outerRingBleed") is { } ob) st.BdOuterRingBleed = ob;
                        if (AutomationJson.GetBool(args, "bdInvertMapping") is { } inv) st.BdInvertMapping = inv;
                        if (AutomationJson.GetBool(args, "bdUseDiffraction") is { } diff) st.BdUseDiffraction = diff;
                    }
                    else
                    {
                        if (AutomationJson.GetString(args, "outputPath") is { } o) st.DvdOutputPath = o;
                        if (AutomationJson.GetString(args, "dataDirectory") is { } d) st.DvdDataDirectory = d;
                        if (AutomationJson.GetString(args, "volumeLabel") is { } v) st.DvdVolumeLabel = v;
                        if (AutomationJson.GetBool(args, "filesAtOuterRing") is { } fo) st.DvdFilesAtOuterRing = fo;
                        if (AutomationJson.GetBool(args, "outerRingBleed") is { } ob) st.DvdOuterRingBleed = ob;
                        if (AutomationJson.GetBool(args, "dvdUseRgbk") is { } r) st.DvdUseRgbk = r;
                        if (AutomationJson.GetBool(args, "dvdReadCompatibility") is { } rc) st.DvdReadCompatibility = rc;
                        if (AutomationJson.GetString(args, "dvdReadCompatibilityMode") is { } rcm) st.DvdReadCompatibilityMode = rcm;
                    }

                    return CaptureStateSnapshot();
                }).ConfigureAwait(false);
                return AutomationToolResult.Ok(snapshot);
            }));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_get_logs",
            "gui",
            "Returns the current job dock log text from the live GUI.",
            AutomationJson.Schema(),
            async (_, _) => AutomationToolResult.Ok(new { logText = await OnUiAsync(() => _shell.LogText).ConfigureAwait(false) })));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_clear_logs",
            "gui",
            "Clears the job dock log in the live GUI.",
            AutomationJson.Schema(),
            async (_, _) =>
            {
                await OnUiAsync(() =>
                {
                    _shell.ClearLog();
                    return true;
                }).ConfigureAwait(false);
                return AutomationToolResult.Ok(new { cleared = true });
            }));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_show_toast",
            "gui",
            "Displays a toast notification inside the running desktop GUI.",
            AutomationJson.Schema(
                p =>
                {
                    p["title"] = AutomationJson.Prop("string", "Toast title.");
                    p["message"] = AutomationJson.Prop("string", "Toast message body.");
                    p["kind"] = AutomationJson.Prop("string", "Toast severity.", ["Info", "Success", "Warning", "Error"], "Info");
                },
                "title", "message"),
            async (args, _) =>
            {
                string title = AutomationJson.RequireString(args, "title");
                string message = AutomationJson.RequireString(args, "message");
                ToastKind kind = Enum.Parse<ToastKind>(AutomationJson.GetString(args, "kind") ?? "Info", ignoreCase: true);
                await OnUiAsync(() =>
                {
                    _shell.ShowToast(title, message, kind);
                    return true;
                }).ConfigureAwait(false);
                return AutomationToolResult.Ok(new { shown = true, title, message, kind = kind.ToString() });
            }));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_screenshot",
            "gui",
            "Captures a PNG screenshot of the live Disc Image Studio window, saves it to disk (optional), and returns it as an MCP base64 image block.",
            AutomationJson.Schema(p =>
            {
                p["outputPath"] = AutomationJson.Prop("string", "Optional PNG file path to save the screenshot.");
                p["includeBase64"] = AutomationJson.Prop("boolean", "Include base64 PNG image block in MCP response.", defaultValue: true);
            }),
            async (args, _) =>
            {
                string? outputPath = AutomationJson.GetString(args, "outputPath");
                bool includeBase64 = AutomationJson.GetBool(args, "includeBase64") ?? true;

                (byte[] pngBytes, int width, int height) = await OnUiAsync(() =>
                {
                    _window.UpdateLayout();
                    int w = Math.Max(1, (int)Math.Round(_window.ActualWidth));
                    int h = Math.Max(1, (int)Math.Round(_window.ActualHeight));
                    RenderTargetBitmap rtb = new(w, h, 96, 96, PixelFormats.Pbgra32);
                    rtb.Render(_window);
                    PngBitmapEncoder encoder = new();
                    encoder.Frames.Add(BitmapFrame.Create(rtb));
                    using MemoryStream ms = new();
                    encoder.Save(ms);
                    return (ms.ToArray(), w, h);
                }).ConfigureAwait(false);

                string? savedPath = null;
                if (!string.IsNullOrWhiteSpace(outputPath))
                {
                    savedPath = Path.GetFullPath(outputPath);
                    string? dir = Path.GetDirectoryName(savedPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    await File.WriteAllBytesAsync(savedPath, pngBytes).ConfigureAwait(false);
                }

                List<AutomationContentBlock> extras = [];
                if (includeBase64)
                {
                    extras.Add(AutomationContentBlock.FromImage(Convert.ToBase64String(pngBytes), "image/png"));
                }

                return AutomationToolResult.Ok(
                    new { width, height, bytes = pngBytes.Length, savedPath },
                    extraContent: extras);
            }));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_settings_get",
            "gui",
            "Returns the current desktop application settings (theme, language, defaultProjectDirectory, cacheDirectory).",
            AutomationJson.Schema(),
            async (_, _) => AutomationToolResult.Ok(await OnUiAsync(_getSettings).ConfigureAwait(false))));

        registry.RegisterTool(new AutomationToolDefinition(
            "gui_settings_update",
            "gui",
            "Updates desktop application settings (theme, language, defaultProjectDirectory, cacheDirectory) live.",
            AutomationJson.Schema(p =>
            {
                p["theme"] = AutomationJson.Prop("string", "UI theme.", ["Dark", "Light", "System"]);
                p["language"] = AutomationJson.Prop("string", "UI language (zh-CN, zh-TW, en, ja, tr, es, cs, pt-BR, system).");
                p["defaultProjectDirectory"] = AutomationJson.Prop("string", "Default projects folder.");
                p["cacheDirectory"] = AutomationJson.Prop("string", "Cache folder.");
            }),
            async (args, _) =>
            {
                AppSettings updated = await OnUiAsync(() =>
                {
                    AppSettings cur = _getSettings();
                    AppTheme theme = AutomationJson.GetString(args, "theme") is { } t
                        ? Enum.Parse<AppTheme>(t, ignoreCase: true)
                        : cur.Theme;
                    AppSettings next = (cur with
                    {
                        Theme = theme,
                        Language = AutomationJson.GetString(args, "language") ?? cur.Language,
                        DefaultProjectDirectory = AutomationJson.GetString(args, "defaultProjectDirectory") ?? cur.DefaultProjectDirectory,
                        CacheDirectory = AutomationJson.GetString(args, "cacheDirectory") ?? cur.CacheDirectory,
                    }).Normalize();
                    _applySettings(next);
                    return next;
                }).ConfigureAwait(false);
                return AutomationToolResult.Ok(updated);
            }));
    }

    public override void RegisterResources(AutomationToolRegistry registry)
    {
        base.RegisterResources(registry);
        registry.RegisterResource(new AutomationResourceDefinition(
            "disc://gui/state",
            "Live Desktop GUI State",
            "Live snapshot of the running Disc Image Studio desktop window, open project, layers, geometry, tone, and job dock.",
            "application/json",
            async _ => JsonSerializer.Serialize(await OnUiAsync(CaptureStateSnapshot).ConfigureAwait(false), AutomationJson.Options)));
    }

    private object CaptureStateSnapshot()
    {
        return new
        {
            workspace = _shell.CurrentWorkspace.ToString(),
            isProjectOpen = _shell.IsProjectOpen,
            isBusy = _shell.IsBusy,
            projectFilePath = _shell.ProjectFilePath,
            projectTitle = _shell.ProjectTitleDisplay,
            family = _shell.CurrentProject?.DiscFamily,
            tone = _shell.State.Tone,
            layerCount = _shell.Design.Layers.Count,
            layers = CaptureLayers(),
            settings = _getSettings(),
        };
    }

    private object[] CaptureLayers()
        => _shell.Design.Layers.Select(LayerDto).ToArray();

    private static object LayerDto(DesignLayerViewModel l) => new
    {
        l.Id,
        l.Name,
        l.ImagePath,
        visible = l.IsVisible,
        l.TranslateXMm,
        l.TranslateYMm,
        l.RotationDeg,
        l.Scale,
        l.HasImage,
    };

    private Task<T> OnUiAsync<T>(Func<T> func)
        => _window.Dispatcher.InvokeAsync(func).Task;

    private async Task OnUiTaskAsync(Func<Task> func)
    {
        Task inner = await _window.Dispatcher.InvokeAsync(func).Task.ConfigureAwait(false);
        await inner.ConfigureAwait(false);
    }

    private static string Fmt(double value) => value.ToString("G17", CultureInfo.InvariantCulture);
}
