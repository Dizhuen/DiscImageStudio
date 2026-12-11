using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using DiscImageStudio.Core;
using DiscImageStudio.Core.Calibration;
using DiscImageStudio.ImageIO;

namespace DiscImageStudio.Automation;

/// <summary>
/// Central registry of all AI-accessible tools, MCP resources, and MCP prompts for Disc Image Studio.
/// Covers 100% of cross-platform core functionality (CD/DVD/Blu-ray engines, projects, layers,
/// composition, presets, tone mapping, calibration, background jobs) and accepts an optional
/// <see cref="IAutomationBridge"/> to add Windows IMAPI2 burning and live WPF GUI control.
/// </summary>
public sealed class AutomationToolRegistry
{
    private readonly DiscModuleCatalog _catalog;
    private readonly IAutomationBridge? _bridge;
    private readonly Dictionary<string, AutomationToolDefinition> _tools = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AutomationToolDefinition> _orderedTools = [];
    private readonly Dictionary<string, AutomationResourceDefinition> _resources = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AutomationResourceDefinition> _orderedResources = [];
    private readonly Dictionary<string, AutomationPromptDefinition> _prompts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AutomationPromptDefinition> _orderedPrompts = [];

    public AutomationToolRegistry(
        DiscModuleCatalog catalog,
        AutomationJobManager jobs,
        IAutomationBridge? bridge = null,
        string version = "1.8.0")
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        Jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
        _bridge = bridge;
        Version = version;

        RegisterSystemTools();
        RegisterPresetTools();
        RegisterProjectTools();
        RegisterModuleCommandTools();
        RegisterCalibrationTools();
        RegisterImageTools();
        RegisterJobTools();
        RegisterCoreResources();
        RegisterCorePrompts();

        _bridge?.RegisterTools(this);
        _bridge?.RegisterResources(this);
    }

    public AutomationJobManager Jobs { get; }

    public string Version { get; }

    public string ModeName => _bridge?.ModeName ?? "headless-cli";

    public IReadOnlyList<AutomationToolDefinition> GetTools() => _orderedTools;

    public IReadOnlyList<AutomationResourceDefinition> GetResources() => _orderedResources;

    public IReadOnlyList<AutomationPromptDefinition> GetPrompts() => _orderedPrompts;

    public void RegisterTool(AutomationToolDefinition tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        if (_tools.ContainsKey(tool.Name))
        {
            _orderedTools.RemoveAll(t => t.Name.Equals(tool.Name, StringComparison.OrdinalIgnoreCase));
        }

        _tools[tool.Name] = tool;
        _orderedTools.Add(tool);
    }

    public void RegisterResource(AutomationResourceDefinition resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (_resources.ContainsKey(resource.Uri))
        {
            _orderedResources.RemoveAll(r => r.Uri.Equals(resource.Uri, StringComparison.OrdinalIgnoreCase));
        }

        _resources[resource.Uri] = resource;
        _orderedResources.Add(resource);
    }

    public void RegisterPrompt(AutomationPromptDefinition prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        if (_prompts.ContainsKey(prompt.Name))
        {
            _orderedPrompts.RemoveAll(p => p.Name.Equals(prompt.Name, StringComparison.OrdinalIgnoreCase));
        }

        _prompts[prompt.Name] = prompt;
        _orderedPrompts.Add(prompt);
    }

    public async Task<AutomationToolResult> InvokeToolAsync(
        string name,
        JsonObject arguments,
        CancellationToken cancellationToken = default)
    {
        if (!_tools.TryGetValue(name, out AutomationToolDefinition? tool))
        {
            return AutomationToolResult.Fail($"Unknown tool '{name}'. Call tools/list or GET /api/v1/tools to see all available tools.", "unknown_tool");
        }

        try
        {
            return await tool.Handler(arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return AutomationToolResult.Fail($"Tool '{name}' was cancelled.", "cancelled");
        }
        catch (Exception ex)
        {
            return AutomationToolResult.Fail(ex.Message, ex.GetType().Name);
        }
    }

    public async Task<(AutomationResourceDefinition Resource, string Text)> ReadResourceAsync(
        string uri,
        CancellationToken cancellationToken = default)
    {
        if (!_resources.TryGetValue(uri, out AutomationResourceDefinition? resource))
        {
            throw new KeyNotFoundException($"Resource '{uri}' not found.");
        }

        string text = await resource.Reader(cancellationToken).ConfigureAwait(false);
        return (resource, text);
    }

    public (AutomationPromptDefinition Prompt, string Text) BuildPrompt(string name, JsonObject arguments)
    {
        if (!_prompts.TryGetValue(name, out AutomationPromptDefinition? prompt))
        {
            throw new KeyNotFoundException($"Prompt '{name}' not found.");
        }

        return (prompt, prompt.Builder(arguments));
    }

    private void RegisterSystemTools()
    {
        RegisterTool(new AutomationToolDefinition(
            "system_info",
            "system",
            "Returns Disc Image Studio version, OS/runtime info, active automation mode (headless vs live GUI), capabilities, and loaded disc modules.",
            AutomationJson.Schema(),
            (_, _) =>
            {
                var info = new
                {
                    application = "Disc Image Studio",
                    version = Version,
                    mode = ModeName,
                    osDescription = RuntimeInformation.OSDescription,
                    osArchitecture = RuntimeInformation.OSArchitecture.ToString(),
                    framework = RuntimeInformation.FrameworkDescription,
                    defaultProjectsDirectory = ProjectJsonStore.GetDefaultProjectsDirectory(),
                    defaultPresetsPath = DiscPresetJsonStore.GetDefaultPath(),
                    bridgeCapabilities = _bridge?.Capabilities ?? Array.Empty<string>(),
                    toolCount = _orderedTools.Count,
                    modules = _catalog.Modules.Select(m => new
                    {
                        m.Descriptor.Id,
                        m.Descriptor.DisplayName,
                        family = m.Descriptor.Family.ToString(),
                        m.Descriptor.SupportsCancellation,
                        commands = m.Descriptor.Commands.Select(c => c.Name).ToArray(),
                    }).ToArray(),
                };
                return Task.FromResult(AutomationToolResult.Ok(info));
            }));

        RegisterTool(new AutomationToolDefinition(
            "modules_list",
            "system",
            "Lists all optical disc engine modules (CD, DVD, Blu-ray) with every supported command and full option schema.",
            AutomationJson.Schema(),
            (_, _) =>
            {
                var modules = _catalog.Modules.Select(m => new
                {
                    m.Descriptor.Id,
                    m.Descriptor.DisplayName,
                    family = m.Descriptor.Family.ToString(),
                    m.Descriptor.Description,
                    m.Descriptor.SupportsCancellation,
                    commands = m.Descriptor.Commands.Select(c => new
                    {
                        c.Name,
                        c.DisplayName,
                        c.Description,
                        capabilities = c.Capabilities.ToString(),
                        options = c.Options.Select(o => new
                        {
                            o.Name,
                            o.DisplayName,
                            valueType = o.ValueType.ToString(),
                            o.Required,
                            o.DefaultValue,
                            o.Unit,
                            o.Choices,
                        }).ToArray(),
                    }).ToArray(),
                }).ToArray();
                return Task.FromResult(AutomationToolResult.Ok(new { modules }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "module_run_command",
            "system",
            "Executes any Disc Image Studio engine command (cd-generate, cd-preview-warp, cd-preview-track, solve, encode, calibrate, simulate, selftest, bd-info, bd-probe, bd-encode, bd-generate) with arbitrary arguments. Set async=true for long-running generation jobs.",
            AutomationJson.Schema(
                p =>
                {
                    p["command"] = AutomationJson.Prop("string", "Module command name (e.g., 'cd-generate', 'solve', 'bd-generate', 'selftest').");
                    p["args"] = AutomationJson.ArrayProp("string", "Command-line arguments array (e.g., ['--input', 'art.png', '--output', 'disc.iso']).");
                    p["async"] = AutomationJson.Prop("boolean", "If true, runs in the background and returns a jobId immediately.", defaultValue: false);
                },
                "command"),
            async (args, ct) =>
            {
                string command = AutomationJson.RequireString(args, "command");
                List<string> cliArgs = AutomationJson.GetStringList(args, "args") ?? [];
                bool runAsync = AutomationJson.GetBool(args, "async") ?? false;
                return await ExecuteModuleCommandAsync(command, cliArgs, runAsync, ct).ConfigureAwait(false);
            }));
    }

    private void RegisterPresetTools()
    {
        RegisterTool(new AutomationToolDefinition(
            "presets_list",
            "presets",
            "Lists all built-in and user-defined disc geometry presets for CD, DVD, and Blu-ray.",
            AutomationJson.Schema(p =>
            {
                p["family"] = AutomationJson.Prop("string", "Optional filter by disc family.", ["cd", "dvd", "bd", "all"], "all");
                p["presetsPath"] = AutomationJson.Prop("string", "Optional custom path to disc-presets.json.");
            }),
            (args, _) =>
            {
                string family = (AutomationJson.GetString(args, "family") ?? "all").ToLowerInvariant();
                string path = AutomationJson.GetString(args, "presetsPath") ?? DiscPresetJsonStore.GetDefaultPath();
                DiscPresetJsonDocument builtIn = DiscPresetJsonStore.LoadBuiltIn();
                DiscPresetJsonDocument merged = File.Exists(path)
                    ? DiscPresetJsonStore.Merge(builtIn, DiscPresetJsonStore.Load(path))
                    : builtIn;

                object payload = family switch
                {
                    "cd" => new { presetsPath = path, cdPresets = merged.CdPresets },
                    "dvd" => new { presetsPath = path, dvdPresets = merged.DvdPresets },
                    "bd" => new { presetsPath = path, bluRayPresets = merged.BluRayPresets ?? [] },
                    _ => new
                    {
                        presetsPath = path,
                        cdPresets = merged.CdPresets,
                        dvdPresets = merged.DvdPresets,
                        bluRayPresets = merged.BluRayPresets ?? [],
                        disabledCdPresetIds = merged.DisabledCdPresetIds ?? [],
                        disabledDvdPresetIds = merged.DisabledDvdPresetIds ?? [],
                        disabledBluRayPresetIds = merged.DisabledBluRayPresetIds ?? [],
                    },
                };
                return Task.FromResult(AutomationToolResult.Ok(payload));
            }));

        RegisterTool(new AutomationToolDefinition(
            "presets_get",
            "presets",
            "Gets a single disc preset by family ('cd', 'dvd', 'bd') and preset ID.",
            AutomationJson.Schema(
                p =>
                {
                    p["family"] = AutomationJson.Prop("string", "Disc family.", ["cd", "dvd", "bd"]);
                    p["id"] = AutomationJson.Prop("string", "Preset ID.");
                    p["presetsPath"] = AutomationJson.Prop("string", "Optional custom path to disc-presets.json.");
                },
                "family", "id"),
            (args, _) =>
            {
                string family = AutomationJson.RequireString(args, "family").ToLowerInvariant();
                string id = AutomationJson.RequireString(args, "id");
                string path = AutomationJson.GetString(args, "presetsPath") ?? DiscPresetJsonStore.GetDefaultPath();
                DiscPresetJsonDocument builtIn = DiscPresetJsonStore.LoadBuiltIn();
                DiscPresetJsonDocument merged = File.Exists(path)
                    ? DiscPresetJsonStore.Merge(builtIn, DiscPresetJsonStore.Load(path))
                    : builtIn;

                object? found = family switch
                {
                    "cd" => merged.CdPresets.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)),
                    "dvd" => merged.DvdPresets.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)),
                    "bd" => (merged.BluRayPresets ?? []).FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)),
                    _ => throw new ArgumentException($"Unknown disc family '{family}'. Expected 'cd', 'dvd', or 'bd'."),
                };

                return Task.FromResult(found is null
                    ? AutomationToolResult.Fail($"Preset '{id}' not found for family '{family}'.", "preset_not_found")
                    : AutomationToolResult.Ok(new { family, preset = found }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "presets_upsert",
            "presets",
            "Creates or updates a custom CD, DVD, or Blu-ray disc geometry preset in disc-presets.json.",
            AutomationJson.Schema(
                p =>
                {
                    p["family"] = AutomationJson.Prop("string", "Disc family.", ["cd", "dvd", "bd"]);
                    p["id"] = AutomationJson.Prop("string", "Unique preset identifier (slug).");
                    p["displayName"] = AutomationJson.Prop("string", "Human-readable preset name.");
                    p["description"] = AutomationJson.Prop("string", "Preset description.");
                    p["innerRadiusMm"] = AutomationJson.Prop("number", "Inner recording radius in mm.");
                    p["outerRadiusMm"] = AutomationJson.Prop("number", "Outer recording radius in mm.");
                    p["sectors"] = AutomationJson.Prop("integer", "Total geometry sectors.");
                    p["usableSectors"] = AutomationJson.Prop("integer", "Optional usable payload sectors limit.");
                    p["pitchLinear"] = AutomationJson.Prop("number", "Linear radial pitch coefficient.", defaultValue: 0);
                    p["pitchQuadratic"] = AutomationJson.Prop("number", "Quadratic radial pitch coefficient.", defaultValue: 0);
                    p["pitchCubic"] = AutomationJson.Prop("number", "Cubic radial pitch coefficient.", defaultValue: 0);
                    p["invertMapping"] = AutomationJson.Prop("boolean", "Blu-ray only: invert 3T/6T mapping.", defaultValue: false);
                    p["contributor"] = AutomationJson.Prop("string", "Optional contributor attribution.");
                    p["presetsPath"] = AutomationJson.Prop("string", "Optional custom path to disc-presets.json.");
                },
                "family", "id", "displayName", "innerRadiusMm", "outerRadiusMm", "sectors"),
            (args, _) =>
            {
                string family = AutomationJson.RequireString(args, "family").ToLowerInvariant();
                string id = AutomationJson.RequireString(args, "id").Trim();
                string displayName = AutomationJson.RequireString(args, "displayName").Trim();
                string description = AutomationJson.GetString(args, "description") ?? displayName;
                double r0 = AutomationJson.GetDouble(args, "innerRadiusMm") ?? throw new ArgumentException("innerRadiusMm is required.");
                double r1 = AutomationJson.GetDouble(args, "outerRadiusMm") ?? throw new ArgumentException("outerRadiusMm is required.");
                long sectors = AutomationJson.GetLong(args, "sectors") ?? throw new ArgumentException("sectors is required.");
                long? usableSectors = AutomationJson.GetLong(args, "usableSectors");
                double p1 = AutomationJson.GetDouble(args, "pitchLinear") ?? 0;
                double p2 = AutomationJson.GetDouble(args, "pitchQuadratic") ?? 0;
                double p3 = AutomationJson.GetDouble(args, "pitchCubic") ?? 0;
                bool invert = AutomationJson.GetBool(args, "invertMapping") ?? false;
                string? contributor = AutomationJson.GetString(args, "contributor");
                string path = AutomationJson.GetString(args, "presetsPath") ?? DiscPresetJsonStore.GetDefaultPath();

                DiscPresetJsonDocument doc = File.Exists(path)
                    ? DiscPresetJsonStore.Load(path)
                    : DiscPresetJsonStore.CreateInitialUserDocument();

                List<CdDiscPresetDefinition> cds = [.. doc.CdPresets];
                List<DvdDiscPresetDefinition> dvds = [.. doc.DvdPresets];
                List<BluRayDiscPresetDefinition> bds = [.. (doc.BluRayPresets ?? [])];

                switch (family)
                {
                    case "cd":
                        cds.RemoveAll(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                        cds.Add(new CdDiscPresetDefinition(id, displayName, description, sectors, r0, r1,
                            Contributor: contributor, PitchLinear: p1, PitchQuadratic: p2, PitchCubic: p3, UsableSectors: usableSectors));
                        break;
                    case "dvd":
                        dvds.RemoveAll(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                        dvds.Add(new DvdDiscPresetDefinition(id, displayName, description, checked((uint)sectors), r0, r1,
                            PitchLinear: p1, PitchQuadratic: p2, PitchCubic: p3, Contributor: contributor,
                            UsableSectors: usableSectors.HasValue ? checked((uint)usableSectors.Value) : null));
                        break;
                    case "bd":
                        bds.RemoveAll(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                        bds.Add(new BluRayDiscPresetDefinition(id, displayName, description, checked((uint)sectors), r0, r1,
                            InvertMapping: invert, Contributor: contributor, PitchLinear: p1, PitchQuadratic: p2, PitchCubic: p3,
                            UsableSectors: usableSectors.HasValue ? checked((uint)usableSectors.Value) : null));
                        break;
                    default:
                        throw new ArgumentException($"Unknown disc family '{family}'.");
                }

                DiscPresetJsonDocument updated = doc with
                {
                    SchemaVersion = DiscPresetJsonStore.CurrentSchemaVersion,
                    CdPresets = cds,
                    DvdPresets = dvds,
                    BluRayPresets = bds,
                };
                DiscPresetJsonStore.Save(path, updated);
                return Task.FromResult(AutomationToolResult.Ok(new { saved = true, presetsPath = path, family, id }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "presets_delete",
            "presets",
            "Deletes a user preset (or disables a built-in preset) from disc-presets.json.",
            AutomationJson.Schema(
                p =>
                {
                    p["family"] = AutomationJson.Prop("string", "Disc family.", ["cd", "dvd", "bd"]);
                    p["id"] = AutomationJson.Prop("string", "Preset ID to remove or disable.");
                    p["presetsPath"] = AutomationJson.Prop("string", "Optional custom path to disc-presets.json.");
                },
                "family", "id"),
            (args, _) =>
            {
                string family = AutomationJson.RequireString(args, "family").ToLowerInvariant();
                string id = AutomationJson.RequireString(args, "id").Trim();
                string path = AutomationJson.GetString(args, "presetsPath") ?? DiscPresetJsonStore.GetDefaultPath();
                DiscPresetJsonDocument builtIn = DiscPresetJsonStore.LoadBuiltIn();
                DiscPresetJsonDocument doc = File.Exists(path)
                    ? DiscPresetJsonStore.Load(path)
                    : DiscPresetJsonStore.CreateInitialUserDocument();

                List<CdDiscPresetDefinition> cds = [.. doc.CdPresets];
                List<DvdDiscPresetDefinition> dvds = [.. doc.DvdPresets];
                List<BluRayDiscPresetDefinition> bds = [.. (doc.BluRayPresets ?? [])];
                List<string> disabledCd = [.. (doc.DisabledCdPresetIds ?? [])];
                List<string> disabledDvd = [.. (doc.DisabledDvdPresetIds ?? [])];
                List<string> disabledBd = [.. (doc.DisabledBluRayPresetIds ?? [])];

                switch (family)
                {
                    case "cd":
                        cds.RemoveAll(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                        if (builtIn.CdPresets.Any(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                            && !disabledCd.Contains(id, StringComparer.OrdinalIgnoreCase))
                        {
                            disabledCd.Add(id);
                        }
                        break;
                    case "dvd":
                        dvds.RemoveAll(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                        if (builtIn.DvdPresets.Any(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                            && !disabledDvd.Contains(id, StringComparer.OrdinalIgnoreCase))
                        {
                            disabledDvd.Add(id);
                        }
                        break;
                    case "bd":
                        bds.RemoveAll(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                        if ((builtIn.BluRayPresets ?? []).Any(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                            && !disabledBd.Contains(id, StringComparer.OrdinalIgnoreCase))
                        {
                            disabledBd.Add(id);
                        }
                        break;
                    default:
                        throw new ArgumentException($"Unknown disc family '{family}'.");
                }

                DiscPresetJsonDocument updated = doc with
                {
                    SchemaVersion = DiscPresetJsonStore.CurrentSchemaVersion,
                    CdPresets = cds,
                    DvdPresets = dvds,
                    BluRayPresets = bds,
                    DisabledCdPresetIds = disabledCd.Count > 0 ? disabledCd : null,
                    DisabledDvdPresetIds = disabledDvd.Count > 0 ? disabledDvd : null,
                    DisabledBluRayPresetIds = disabledBd.Count > 0 ? disabledBd : null,
                };
                DiscPresetJsonStore.Save(path, updated);
                return Task.FromResult(AutomationToolResult.Ok(new { deleted = true, presetsPath = path, family, id }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "presets_restore_builtin",
            "presets",
            "Re-enables all disabled built-in disc presets in disc-presets.json.",
            AutomationJson.Schema(p =>
            {
                p["presetsPath"] = AutomationJson.Prop("string", "Optional custom path to disc-presets.json.");
            }),
            (args, _) =>
            {
                string path = AutomationJson.GetString(args, "presetsPath") ?? DiscPresetJsonStore.GetDefaultPath();
                if (!File.Exists(path))
                {
                    return Task.FromResult(AutomationToolResult.Ok(new { restored = true, presetsPath = path }));
                }

                DiscPresetJsonDocument doc = DiscPresetJsonStore.Load(path);
                DiscPresetJsonDocument updated = doc with
                {
                    DisabledCdPresetIds = null,
                    DisabledDvdPresetIds = null,
                    DisabledBluRayPresetIds = null,
                };
                DiscPresetJsonStore.Save(path, updated);
                return Task.FromResult(AutomationToolResult.Ok(new { restored = true, presetsPath = path }));
            }));
    }

    private void RegisterProjectTools()
    {
        RegisterTool(new AutomationToolDefinition(
            "project_create",
            "project",
            "Creates and saves a new .discproj file for CD, DVD, or Blu-ray, optionally initialized from a disc preset ID.",
            AutomationJson.Schema(
                p =>
                {
                    p["path"] = AutomationJson.Prop("string", "Target file path for the new .discproj file.");
                    p["name"] = AutomationJson.Prop("string", "Project display name.");
                    p["family"] = AutomationJson.Prop("string", "Disc family.", ["cd", "dvd", "bd"], "dvd");
                    p["presetId"] = AutomationJson.Prop("string", "Optional preset ID to initialize geometry.");
                    p["outputPath"] = AutomationJson.Prop("string", "Optional default output file path (.iso, .wav, .raw).");
                    p["innerRadiusMm"] = AutomationJson.Prop("number", "Optional inner radius override in mm.");
                    p["outerRadiusMm"] = AutomationJson.Prop("number", "Optional outer radius override in mm.");
                    p["sectors"] = AutomationJson.Prop("integer", "Optional total sector count override.");
                },
                "path", "name"),
            (args, _) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                string name = AutomationJson.RequireString(args, "name").Trim();
                string family = (AutomationJson.GetString(args, "family") ?? "dvd").ToLowerInvariant();
                string? presetId = AutomationJson.GetString(args, "presetId");
                string outputPath = AutomationJson.GetString(args, "outputPath") ?? Path.ChangeExtension(path, family == "cd" ? ".wav" : ".iso");

                ProjectGeometry geometry = ResolveDefaultGeometry(family, presetId);
                geometry = geometry with
                {
                    InnerRadiusMm = AutomationJson.GetDouble(args, "innerRadiusMm") ?? geometry.InnerRadiusMm,
                    OuterRadiusMm = AutomationJson.GetDouble(args, "outerRadiusMm") ?? geometry.OuterRadiusMm,
                    Sectors = AutomationJson.GetLong(args, "sectors") ?? geometry.Sectors,
                };

                string volumeLabel = family switch
                {
                    "cd" => "CD_IMAGE",
                    "bd" => "BD_IMAGE",
                    _ => "DVD_IMAGE",
                };

                DateTimeOffset now = DateTimeOffset.UtcNow;
                ProjectDocument doc = new(
                    ProjectJsonStore.CurrentSchemaVersion,
                    name,
                    family,
                    geometry,
                    [],
                    new ProjectOutputs(outputPath, WriteCue: true, DataDirectory: string.Empty, VolumeLabel: volumeLabel, Interleave: true),
                    CalibrationSessionPath: null,
                    ThumbnailPngBase64: null,
                    CreatedUtc: now,
                    ModifiedUtc: now,
                    Tone: ToneProfile.Photo,
                    BluRay: family == "bd" ? new ProjectBluRaySettings() : null);

                ProjectJsonStore.Save(path, doc);
                return Task.FromResult(AutomationToolResult.Ok(new { path, project = doc }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "project_load",
            "project",
            "Loads and validates an existing .discproj file and returns its complete JSON model.",
            AutomationJson.Schema(p => p["path"] = AutomationJson.Prop("string", "Path to .discproj file."), "path"),
            (args, _) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                ProjectDocument doc = ProjectJsonStore.Load(path);
                return Task.FromResult(AutomationToolResult.Ok(new { path, project = doc }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "project_save",
            "project",
            "Validates and writes a complete ProjectDocument JSON payload to a .discproj file.",
            AutomationJson.Schema(
                p =>
                {
                    p["path"] = AutomationJson.Prop("string", "Target .discproj path.");
                    p["project"] = new JsonObject { ["type"] = "object", ["description"] = "Complete ProjectDocument JSON object." };
                },
                "path", "project"),
            (args, _) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                JsonNode projectNode = args["project"] ?? throw new ArgumentException("Missing 'project' object.");
                ProjectDocument doc = JsonSerializer.Deserialize<ProjectDocument>(projectNode.ToJsonString(), AutomationJson.Options)
                    ?? throw new ArgumentException("Invalid ProjectDocument JSON.");
                doc = doc with { ModifiedUtc = DateTimeOffset.UtcNow };
                ProjectJsonStore.Save(path, doc);
                return Task.FromResult(AutomationToolResult.Ok(new { saved = true, path, project = doc }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "project_update_geometry",
            "project",
            "Updates a .discproj file's disc geometry (inner/outer radius, sectors, usable sectors, and linear/quadratic/cubic pitch coefficients).",
            AutomationJson.Schema(
                p =>
                {
                    p["path"] = AutomationJson.Prop("string", "Path to .discproj file.");
                    p["innerRadiusMm"] = AutomationJson.Prop("number", "Inner radius in mm.");
                    p["outerRadiusMm"] = AutomationJson.Prop("number", "Outer radius in mm.");
                    p["sectors"] = AutomationJson.Prop("integer", "Geometry total sectors.");
                    p["usableSectors"] = AutomationJson.Prop("integer", "Optional usable sectors limit (set <=0 to clear).");
                    p["pitchLinear"] = AutomationJson.Prop("number", "Relative linear pitch coefficient.");
                    p["pitchQuadratic"] = AutomationJson.Prop("number", "Relative quadratic pitch coefficient.");
                    p["pitchCubic"] = AutomationJson.Prop("number", "Relative cubic pitch coefficient.");
                },
                "path"),
            (args, _) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                ProjectDocument doc = ProjectJsonStore.Load(path);
                long? usableArg = AutomationJson.GetLong(args, "usableSectors");
                long? nextUsable = usableArg.HasValue ? (usableArg.Value <= 0 ? null : usableArg.Value) : doc.Geometry.UsableSectors;
                ProjectGeometry geom = doc.Geometry with
                {
                    InnerRadiusMm = AutomationJson.GetDouble(args, "innerRadiusMm") ?? doc.Geometry.InnerRadiusMm,
                    OuterRadiusMm = AutomationJson.GetDouble(args, "outerRadiusMm") ?? doc.Geometry.OuterRadiusMm,
                    Sectors = AutomationJson.GetLong(args, "sectors") ?? doc.Geometry.Sectors,
                    UsableSectors = nextUsable,
                    PitchLinear = AutomationJson.GetDouble(args, "pitchLinear") ?? doc.Geometry.PitchLinear,
                    PitchQuadratic = AutomationJson.GetDouble(args, "pitchQuadratic") ?? doc.Geometry.PitchQuadratic,
                    PitchCubic = AutomationJson.GetDouble(args, "pitchCubic") ?? doc.Geometry.PitchCubic,
                };
                ProjectDocument updated = doc with { Geometry = geom, ModifiedUtc = DateTimeOffset.UtcNow };
                ProjectJsonStore.Save(path, updated);
                return Task.FromResult(AutomationToolResult.Ok(new { path, geometry = updated.Geometry }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "project_update_tone",
            "project",
            "Updates tone mapping settings (ditherStrength, levels, brightness, srgbLinearization) in a .discproj file.",
            AutomationJson.Schema(
                p =>
                {
                    p["path"] = AutomationJson.Prop("string", "Path to .discproj file.");
                    p["ditherStrength"] = AutomationJson.Prop("number", "Byte-level dither strength 0..1.");
                    p["levels"] = AutomationJson.Prop("integer", "Tone levels: 2 (CD/DVD/BD) or 4 (CD only).");
                    p["brightness"] = AutomationJson.Prop("number", "Brightness offset -64..64.");
                    p["srgbLinearization"] = AutomationJson.Prop("boolean", "Enable sRGB gamma linearization.");
                },
                "path"),
            (args, _) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                ProjectDocument doc = ProjectJsonStore.Load(path);
                ToneProfile current = doc.Tone ?? ToneProfile.Photo;
                ToneProfile next = new(
                    AutomationJson.GetDouble(args, "ditherStrength") ?? current.DitherStrength,
                    AutomationJson.GetInt(args, "levels") ?? current.Levels,
                    AutomationJson.GetDouble(args, "brightness") ?? current.Brightness,
                    AutomationJson.GetBool(args, "srgbLinearization") ?? current.SrgbLinearization);
                next.Validate();
                ProjectDocument updated = doc with { Tone = next, ModifiedUtc = DateTimeOffset.UtcNow };
                ProjectJsonStore.Save(path, updated);
                return Task.FromResult(AutomationToolResult.Ok(new { path, tone = updated.Tone }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "project_update_outputs",
            "project",
            "Updates output, hybrid data filesystem, RGBK color mode, read compatibility, and Blu-ray diffraction settings in a .discproj file.",
            AutomationJson.Schema(
                p =>
                {
                    p["path"] = AutomationJson.Prop("string", "Path to .discproj file.");
                    p["outputPath"] = AutomationJson.Prop("string", "Target output path (.iso, .wav, .raw).");
                    p["writeCue"] = AutomationJson.Prop("boolean", "Write CUE sheet next to WAV (CD).");
                    p["dataDirectory"] = AutomationJson.Prop("string", "Folder of files to include on hybrid disc.");
                    p["volumeLabel"] = AutomationJson.Prop("string", "ISO9660/UDF volume label.");
                    p["interleave"] = AutomationJson.Prop("boolean", "CD-DA delay interleave.");
                    p["filesAtOuterRing"] = AutomationJson.Prop("boolean", "Place data files at outer ring instead of inner ring.");
                    p["dvdReadCompatibility"] = AutomationJson.Prop("boolean", "Enable DVD read/write compatibility mode.");
                    p["dvdReadCompatibilityMode"] = AutomationJson.Prop("string", "DVD compatibility mode level ('1', '2', '3').");
                    p["outerRingBleed"] = AutomationJson.Prop("boolean", "Enable outer ring bleed.");
                    p["dvdUseRgbk"] = AutomationJson.Prop("boolean", "Enable DVD RGBK color diffraction artwork mode.");
                    p["cdUseRgbk"] = AutomationJson.Prop("boolean", "Enable CD RGBK color diffraction artwork mode.");
                    p["bdInvertMapping"] = AutomationJson.Prop("boolean", "Blu-ray: invert 3T/6T polarity.");
                    p["bdUseDiffraction"] = AutomationJson.Prop("boolean", "Blu-ray: enable color diffraction artwork mode.");
                },
                "path"),
            (args, _) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                ProjectDocument doc = ProjectJsonStore.Load(path);
                ProjectOutputs o = doc.Outputs with
                {
                    OutputPath = AutomationJson.GetString(args, "outputPath") ?? doc.Outputs.OutputPath,
                    WriteCue = AutomationJson.GetBool(args, "writeCue") ?? doc.Outputs.WriteCue,
                    DataDirectory = AutomationJson.GetString(args, "dataDirectory") ?? doc.Outputs.DataDirectory,
                    VolumeLabel = AutomationJson.GetString(args, "volumeLabel") ?? doc.Outputs.VolumeLabel,
                    Interleave = AutomationJson.GetBool(args, "interleave") ?? doc.Outputs.Interleave,
                    FilesAtOuterRing = AutomationJson.GetBool(args, "filesAtOuterRing") ?? doc.Outputs.FilesAtOuterRing,
                    DvdReadCompatibility = AutomationJson.GetBool(args, "dvdReadCompatibility") ?? doc.Outputs.DvdReadCompatibility,
                    DvdReadCompatibilityMode = AutomationJson.GetString(args, "dvdReadCompatibilityMode") ?? doc.Outputs.DvdReadCompatibilityMode,
                    OuterRingBleed = AutomationJson.GetBool(args, "outerRingBleed") ?? doc.Outputs.OuterRingBleed,
                    DvdUseRgbk = AutomationJson.GetBool(args, "dvdUseRgbk") ?? doc.Outputs.DvdUseRgbk,
                    CdUseRgbk = AutomationJson.GetBool(args, "cdUseRgbk") ?? doc.Outputs.CdUseRgbk,
                };
                ProjectBluRaySettings? bd = doc.IsBluRay
                    ? (doc.BluRay ?? new ProjectBluRaySettings()) with
                    {
                        InvertMapping = AutomationJson.GetBool(args, "bdInvertMapping") ?? (doc.BluRay?.InvertMapping ?? false),
                        UseDiffraction = AutomationJson.GetBool(args, "bdUseDiffraction") ?? (doc.BluRay?.UseDiffraction ?? false),
                    }
                    : doc.BluRay;

                ProjectDocument updated = doc with { Outputs = o, BluRay = bd, ModifiedUtc = DateTimeOffset.UtcNow };
                ProjectJsonStore.Save(path, updated);
                return Task.FromResult(AutomationToolResult.Ok(new { path, outputs = updated.Outputs, bluRay = updated.BluRay }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "project_layers_list",
            "project",
            "Lists all design layers in a .discproj file.",
            AutomationJson.Schema(p => p["path"] = AutomationJson.Prop("string", "Path to .discproj file."), "path"),
            (args, _) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                ProjectDocument doc = ProjectJsonStore.Load(path);
                return Task.FromResult(AutomationToolResult.Ok(new { path, count = doc.Layers.Count, layers = doc.Layers }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "project_layer_add",
            "project",
            "Adds a new image design layer to a .discproj file.",
            AutomationJson.Schema(
                p =>
                {
                    p["path"] = AutomationJson.Prop("string", "Path to .discproj file.");
                    p["imagePath"] = AutomationJson.Prop("string", "Absolute path to PNG/JPEG/BMP/GIF/SVG image.");
                    p["name"] = AutomationJson.Prop("string", "Optional layer display name.");
                    p["visible"] = AutomationJson.Prop("boolean", "Whether layer is visible.", defaultValue: true);
                    p["translateXMm"] = AutomationJson.Prop("number", "Horizontal offset in mm (+right).", defaultValue: 0);
                    p["translateYMm"] = AutomationJson.Prop("number", "Vertical offset in mm (+down).", defaultValue: 0);
                    p["rotationDeg"] = AutomationJson.Prop("number", "Clockwise rotation in degrees.", defaultValue: 0);
                    p["scale"] = AutomationJson.Prop("number", "Scale multiplier (1.0 = fitted to disc diameter).", defaultValue: 1.0);
                },
                "path", "imagePath"),
            (args, _) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                string imagePath = Path.GetFullPath(AutomationJson.RequireString(args, "imagePath"));
                ProjectDocument doc = ProjectJsonStore.Load(path);
                ProjectLayer layer = new(
                    Guid.NewGuid().ToString("N"),
                    AutomationJson.GetString(args, "name") ?? Path.GetFileNameWithoutExtension(imagePath),
                    imagePath,
                    AutomationJson.GetBool(args, "visible") ?? true,
                    AutomationJson.GetDouble(args, "translateXMm") ?? 0,
                    AutomationJson.GetDouble(args, "translateYMm") ?? 0,
                    AutomationJson.GetDouble(args, "rotationDeg") ?? 0,
                    AutomationJson.GetDouble(args, "scale") ?? 1.0);
                List<ProjectLayer> layers = [.. doc.Layers, layer];
                ProjectDocument updated = doc with { Layers = layers, ModifiedUtc = DateTimeOffset.UtcNow };
                ProjectJsonStore.Save(path, updated);
                return Task.FromResult(AutomationToolResult.Ok(new { path, layer, layerCount = layers.Count }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "project_layer_update",
            "project",
            "Updates transform, visibility, name, or image path of an existing layer in a .discproj file.",
            AutomationJson.Schema(
                p =>
                {
                    p["path"] = AutomationJson.Prop("string", "Path to .discproj file.");
                    p["layerId"] = AutomationJson.Prop("string", "Layer ID to update.");
                    p["name"] = AutomationJson.Prop("string", "New layer name.");
                    p["imagePath"] = AutomationJson.Prop("string", "New absolute image path.");
                    p["visible"] = AutomationJson.Prop("boolean", "Visibility flag.");
                    p["translateXMm"] = AutomationJson.Prop("number", "Horizontal offset in mm.");
                    p["translateYMm"] = AutomationJson.Prop("number", "Vertical offset in mm.");
                    p["rotationDeg"] = AutomationJson.Prop("number", "Clockwise rotation in degrees.");
                    p["scale"] = AutomationJson.Prop("number", "Scale factor (>0).");
                },
                "path", "layerId"),
            (args, _) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                string layerId = AutomationJson.RequireString(args, "layerId");
                ProjectDocument doc = ProjectJsonStore.Load(path);
                List<ProjectLayer> layers = [.. doc.Layers];
                int idx = layers.FindIndex(l => l.Id.Equals(layerId, StringComparison.OrdinalIgnoreCase));
                if (idx < 0)
                {
                    return Task.FromResult(AutomationToolResult.Fail($"Layer '{layerId}' not found.", "layer_not_found"));
                }

                ProjectLayer cur = layers[idx];
                string? newImg = AutomationJson.GetString(args, "imagePath");
                ProjectLayer next = cur with
                {
                    Name = AutomationJson.GetString(args, "name") ?? cur.Name,
                    ImagePath = newImg is not null ? Path.GetFullPath(newImg) : cur.ImagePath,
                    Visible = AutomationJson.GetBool(args, "visible") ?? cur.Visible,
                    TranslateXMm = AutomationJson.GetDouble(args, "translateXMm") ?? cur.TranslateXMm,
                    TranslateYMm = AutomationJson.GetDouble(args, "translateYMm") ?? cur.TranslateYMm,
                    RotationDeg = AutomationJson.GetDouble(args, "rotationDeg") ?? cur.RotationDeg,
                    Scale = AutomationJson.GetDouble(args, "scale") ?? cur.Scale,
                };
                layers[idx] = next;
                ProjectDocument updated = doc with { Layers = layers, ModifiedUtc = DateTimeOffset.UtcNow };
                ProjectJsonStore.Save(path, updated);
                return Task.FromResult(AutomationToolResult.Ok(new { path, layer = next }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "project_layer_reorder",
            "project",
            "Moves a layer to a new 0-based index in a .discproj file.",
            AutomationJson.Schema(
                p =>
                {
                    p["path"] = AutomationJson.Prop("string", "Path to .discproj file.");
                    p["layerId"] = AutomationJson.Prop("string", "Layer ID to move.");
                    p["targetIndex"] = AutomationJson.Prop("integer", "Target 0-based index.");
                },
                "path", "layerId", "targetIndex"),
            (args, _) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                string layerId = AutomationJson.RequireString(args, "layerId");
                int targetIndex = AutomationJson.GetInt(args, "targetIndex") ?? 0;
                ProjectDocument doc = ProjectJsonStore.Load(path);
                List<ProjectLayer> layers = [.. doc.Layers];
                int idx = layers.FindIndex(l => l.Id.Equals(layerId, StringComparison.OrdinalIgnoreCase));
                if (idx < 0)
                {
                    return Task.FromResult(AutomationToolResult.Fail($"Layer '{layerId}' not found.", "layer_not_found"));
                }

                ProjectLayer item = layers[idx];
                layers.RemoveAt(idx);
                layers.Insert(Math.Clamp(targetIndex, 0, layers.Count), item);
                ProjectDocument updated = doc with { Layers = layers, ModifiedUtc = DateTimeOffset.UtcNow };
                ProjectJsonStore.Save(path, updated);
                return Task.FromResult(AutomationToolResult.Ok(new { path, layers }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "project_layer_remove",
            "project",
            "Removes a layer by ID from a .discproj file.",
            AutomationJson.Schema(
                p =>
                {
                    p["path"] = AutomationJson.Prop("string", "Path to .discproj file.");
                    p["layerId"] = AutomationJson.Prop("string", "Layer ID to remove.");
                },
                "path", "layerId"),
            (args, _) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                string layerId = AutomationJson.RequireString(args, "layerId");
                ProjectDocument doc = ProjectJsonStore.Load(path);
                List<ProjectLayer> layers = [.. doc.Layers];
                int removed = layers.RemoveAll(l => l.Id.Equals(layerId, StringComparison.OrdinalIgnoreCase));
                if (removed == 0)
                {
                    return Task.FromResult(AutomationToolResult.Fail($"Layer '{layerId}' not found.", "layer_not_found"));
                }

                ProjectDocument updated = doc with { Layers = layers, ModifiedUtc = DateTimeOffset.UtcNow };
                ProjectJsonStore.Save(path, updated);
                return Task.FromResult(AutomationToolResult.Ok(new { path, removed = true, remainingCount = layers.Count }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "project_compose_image",
            "project",
            "Composes all visible layers of a .discproj file onto a square PNG canvas (headless, cross-platform).",
            AutomationJson.Schema(
                p =>
                {
                    p["path"] = AutomationJson.Prop("string", "Path to .discproj file.");
                    p["outputPng"] = AutomationJson.Prop("string", "Destination PNG file path.");
                    p["sizePx"] = AutomationJson.Prop("integer", "Canvas width/height in pixels (64..8192).", defaultValue: 2048);
                    p["maskToDiscRing"] = AutomationJson.Prop("boolean", "Mask pixels outside [innerRadiusMm, outerRadiusMm] to background.", defaultValue: false);
                },
                "path", "outputPng"),
            (args, _) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                string outputPng = Path.GetFullPath(AutomationJson.RequireString(args, "outputPng"));
                int sizePx = AutomationJson.GetInt(args, "sizePx") ?? 2048;
                bool mask = AutomationJson.GetBool(args, "maskToDiscRing") ?? false;
                ProjectDocument doc = ProjectJsonStore.Load(path);
                var result = HeadlessLayerComposer.ComposeProjectToPng(doc, outputPng, sizePx, mask);
                return Task.FromResult(AutomationToolResult.Ok(new
                {
                    projectPath = path,
                    outputPath = result.OutputPath,
                    sizePx = result.SizePx,
                    renderedLayers = result.RenderedLayers,
                }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "project_generate_disc",
            "project",
            "End-to-end headless pipeline: composes all visible layers of a .discproj file and generates the final CD/DVD/Blu-ray disc image using the project's geometry, tone, and output settings.",
            AutomationJson.Schema(
                p =>
                {
                    p["path"] = AutomationJson.Prop("string", "Path to .discproj file.");
                    p["outputPath"] = AutomationJson.Prop("string", "Optional output file override (.iso, .wav, .raw).");
                    p["composeSizePx"] = AutomationJson.Prop("integer", "Intermediate composite resolution in pixels.", defaultValue: 2048);
                    p["async"] = AutomationJson.Prop("boolean", "If true, runs in background and returns jobId.", defaultValue: false);
                },
                "path"),
            async (args, ct) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                ProjectDocument doc = ProjectJsonStore.Load(path);
                string output = AutomationJson.GetString(args, "outputPath") ?? doc.Outputs.OutputPath;
                if (string.IsNullOrWhiteSpace(output))
                {
                    throw new ArgumentException("No outputPath specified in arguments or project.outputs.outputPath.");
                }

                output = Path.GetFullPath(output);
                int sizePx = AutomationJson.GetInt(args, "composeSizePx") ?? 2048;
                bool runAsync = AutomationJson.GetBool(args, "async") ?? false;

                string tempComposite = Path.Combine(Path.GetTempPath(), $"discstudio-compose-{Guid.NewGuid():N}.png");
                HeadlessLayerComposer.ComposeProjectToPng(doc, tempComposite, sizePx, maskToDiscRing: false);

                (string command, List<string> cliArgs) = BuildProjectGenerationCommand(doc, tempComposite, output);
                return await ExecuteModuleCommandAsync(command, cliArgs, runAsync, ct).ConfigureAwait(false);
            }));
    }

    private void RegisterModuleCommandTools()
    {
        foreach (IOpticalDiscModule module in _catalog.Modules)
        {
            foreach (DiscCommandDescriptor cmd in module.Descriptor.Commands)
            {
                string toolName = MapCommandToToolName(module.Descriptor.Family, cmd.Name);
                JsonObject schema = BuildCommandSchema(cmd);
                DiscCommandDescriptor capturedCmd = cmd;

                RegisterTool(new AutomationToolDefinition(
                    toolName,
                    module.Descriptor.Family.ToString().ToLowerInvariant(),
                    $"{capturedCmd.DisplayName}: {capturedCmd.Description}",
                    schema,
                    async (args, ct) =>
                    {
                        List<string> cliArgs = [];
                        foreach (DiscOptionDefinition opt in capturedCmd.Options)
                        {
                            string? val = AutomationJson.GetString(args, opt.Name)
                                ?? AutomationJson.GetString(args, ToCamelCase(opt.Name));
                            if (val is not null)
                            {
                                cliArgs.Add("--" + opt.Name);
                                cliArgs.Add(val);
                            }
                        }

                        List<string>? extra = AutomationJson.GetStringList(args, "extraArgs");
                        if (extra is { Count: > 0 })
                        {
                            cliArgs.AddRange(extra);
                        }

                        bool runAsync = AutomationJson.GetBool(args, "async") ?? false;
                        return await ExecuteModuleCommandAsync(capturedCmd.Name, cliArgs, runAsync, ct).ConfigureAwait(false);
                    }));
            }
        }
    }

    private void RegisterCalibrationTools()
    {
        RegisterTool(new AutomationToolDefinition(
            "calibration_create_session",
            "calibration",
            "Creates and saves a new calibration session JSON for CD, DVD, or Blu-ray with a generated CalibrationTarget.",
            AutomationJson.Schema(
                p =>
                {
                    p["path"] = AutomationJson.Prop("string", "Target path for calibration session JSON.");
                    p["kind"] = AutomationJson.Prop("string", "Disc kind.", ["Cd", "Dvd", "BluRay"], "Dvd");
                    p["innerRadiusMm"] = AutomationJson.Prop("number", "Initial inner radius in mm.", defaultValue: 24.0);
                    p["outerRadiusMm"] = AutomationJson.Prop("number", "Initial outer radius in mm.", defaultValue: 58.0);
                    p["sectors"] = AutomationJson.Prop("integer", "Total sectors for calibration target.", defaultValue: 2295104);
                    p["cdInterleave"] = AutomationJson.Prop("boolean", "CD interleave setting.", defaultValue: true);
                },
                "path"),
            (args, _) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                string kindText = AutomationJson.GetString(args, "kind") ?? "Dvd";
                CalibrationDiscKind kind = Enum.Parse<CalibrationDiscKind>(kindText, ignoreCase: true);
                double r0 = AutomationJson.GetDouble(args, "innerRadiusMm") ?? (kind == CalibrationDiscKind.Cd ? 24.5 : 24.0);
                double r1 = AutomationJson.GetDouble(args, "outerRadiusMm") ?? (kind == CalibrationDiscKind.Cd ? 56.8 : 58.0);
                long sectors = AutomationJson.GetLong(args, "sectors") ?? kind switch
                {
                    CalibrationDiscKind.Cd => 359_849,
                    CalibrationDiscKind.BluRay => ProjectDocument.BluRaySectorsPerLayer,
                    _ => 2_295_104,
                };
                bool cdInterleave = AutomationJson.GetBool(args, "cdInterleave") ?? true;

                double linearDensity = kind switch
                {
                    CalibrationDiscKind.Cd => 1_200.0,
                    CalibrationDiscKind.BluRay => CalibrationParameters.BluRayChannelBitLengthNm,
                    _ => 133.3,
                };
                CalibrationParameters parameters = new(kind, r0, r1, sectors, linearDensity);
                CalibrationTarget target = CalibrationTarget.Create(parameters);
                CalibrationSession session = new(target, [], CdInterleave: cdInterleave);
                CalibrationSessionJson.Save(path, session);

                return Task.FromResult(AutomationToolResult.Ok(new
                {
                    path,
                    targetId = target.Id,
                    kind = kind.ToString(),
                    parameters = target.Parameters,
                }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "calibration_load_session",
            "calibration",
            "Loads and validates a calibration session JSON file.",
            AutomationJson.Schema(p => p["path"] = AutomationJson.Prop("string", "Path to calibration session JSON."), "path"),
            (args, _) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                CalibrationSession session = CalibrationSessionJson.Load(path);
                return Task.FromResult(AutomationToolResult.Ok(new
                {
                    path,
                    targetId = session.Target.Id,
                    parameters = session.Target.Parameters,
                    observationCount = session.Observations.Count,
                    hasPhoto = session.Photo is not null,
                    confirmedFit = session.ConfirmedFit,
                }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "calibration_render_target",
            "calibration",
            "Renders a calibration target pattern from a calibration session to a grayscale PNG image ready for disc generation/burning.",
            AutomationJson.Schema(
                p =>
                {
                    p["sessionPath"] = AutomationJson.Prop("string", "Path to calibration session JSON.");
                    p["outputPng"] = AutomationJson.Prop("string", "Destination PNG file path.");
                    p["sizePx"] = AutomationJson.Prop("integer", "Output PNG size in pixels (256..4096).", defaultValue: 2048);
                },
                "sessionPath", "outputPng"),
            (args, _) =>
            {
                string sessionPath = Path.GetFullPath(AutomationJson.RequireString(args, "sessionPath"));
                string outputPng = Path.GetFullPath(AutomationJson.RequireString(args, "outputPng"));
                int sizePx = Math.Clamp(AutomationJson.GetInt(args, "sizePx") ?? 2048, 256, 4096);
                CalibrationSession session = CalibrationSessionJson.Load(sessionPath);

                double outer = session.Target.Parameters.OuterRadiusMm;
                double mmPerPixel = (outer * 2.0) / sizePx;
                double half = (sizePx - 1) * 0.5;
                byte[] gray = new byte[sizePx * sizePx];
                Parallel.For(0, sizePx, py =>
                {
                    double yMm = (py - half) * mmPerPixel;
                    int row = py * sizePx;
                    for (int px = 0; px < sizePx; px++)
                    {
                        double xMm = (px - half) * mmPerPixel;
                        gray[row + px] = session.Target.Sample(xMm, yMm);
                    }
                });

                string? dir = Path.GetDirectoryName(outputPng);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                RasterCodec.SavePng(outputPng, sizePx, sizePx, gray, grayscale: true);
                return Task.FromResult(AutomationToolResult.Ok(new
                {
                    sessionPath,
                    outputPath = outputPng,
                    sizePx,
                    targetId = session.Target.Id,
                }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "calibration_fit_observations",
            "calibration",
            "Runs the mathematical calibration fitter on a calibration session's observations (or newly supplied observations) and returns fitted geometry parameters and RMS error.",
            AutomationJson.Schema(
                p =>
                {
                    p["sessionPath"] = AutomationJson.Prop("string", "Path to calibration session JSON.");
                    p["saveResult"] = AutomationJson.Prop("boolean", "If true and fit succeeds, updates the session file.", defaultValue: false);
                },
                "sessionPath"),
            (args, _) =>
            {
                string sessionPath = Path.GetFullPath(AutomationJson.RequireString(args, "sessionPath"));
                CalibrationSession session = CalibrationSessionJson.Load(sessionPath);
                CalibrationFitResult result = CalibrationFitter.Fit(session.Target, session.Observations, session.FitOptions);
                return Task.FromResult(AutomationToolResult.Ok(new
                {
                    sessionPath,
                    succeeded = result.Succeeded,
                    bestParameters = result.BestParameters,
                    rmsErrorMm = result.RmsErrorMm,
                    rotationRadians = result.RotationRadians,
                    candidateCount = result.Candidates.Count,
                    candidates = result.Candidates,
                    warnings = result.Warnings,
                }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "calibration_apply_to_project",
            "calibration",
            "Applies fitted calibration geometry (from confirmedFit or target parameters in a calibration session) directly into a .discproj file.",
            AutomationJson.Schema(
                p =>
                {
                    p["sessionPath"] = AutomationJson.Prop("string", "Path to calibration session JSON.");
                    p["projectPath"] = AutomationJson.Prop("string", "Path to target .discproj file.");
                },
                "sessionPath", "projectPath"),
            (args, _) =>
            {
                string sessionPath = Path.GetFullPath(AutomationJson.RequireString(args, "sessionPath"));
                string projectPath = Path.GetFullPath(AutomationJson.RequireString(args, "projectPath"));
                CalibrationSession session = CalibrationSessionJson.Load(sessionPath);
                CalibrationParameters fitted = session.ConfirmedFit?.Result.BestParameters ?? session.Target.Parameters;
                ProjectDocument doc = ProjectJsonStore.Load(projectPath);
                ProjectGeometry geom = doc.Geometry with
                {
                    InnerRadiusMm = fitted.InnerRadiusMm,
                    OuterRadiusMm = fitted.OuterRadiusMm,
                    Sectors = fitted.Sectors,
                    PitchLinear = fitted.PitchLinear,
                    PitchQuadratic = fitted.PitchQuadratic,
                    PitchCubic = fitted.PitchCubic,
                };
                ProjectDocument updated = doc with
                {
                    Geometry = geom,
                    CalibrationSessionPath = sessionPath,
                    ModifiedUtc = DateTimeOffset.UtcNow,
                };
                ProjectJsonStore.Save(projectPath, updated);
                return Task.FromResult(AutomationToolResult.Ok(new
                {
                    projectPath,
                    sessionPath,
                    appliedGeometry = updated.Geometry,
                }));
            }));
    }

    private void RegisterImageTools()
    {
        RegisterTool(new AutomationToolDefinition(
            "image_inspect",
            "image",
            "Inspects an image file (PNG, JPEG, BMP, GIF) and returns width, height, file size, and average luminance.",
            AutomationJson.Schema(p => p["path"] = AutomationJson.Prop("string", "Path to image file."), "path"),
            (args, _) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                FileInfo fi = new(path);
                BgraRaster raster = RasterCodec.LoadBgra32(path);
                double lumaSum = 0;
                int pixelCount = raster.Width * raster.Height;
                for (int i = 0; i < raster.Pixels.Length; i += 4)
                {
                    lumaSum += 0.114 * raster.Pixels[i] + 0.587 * raster.Pixels[i + 1] + 0.299 * raster.Pixels[i + 2];
                }

                return Task.FromResult(AutomationToolResult.Ok(new
                {
                    path,
                    fileBytes = fi.Length,
                    width = raster.Width,
                    height = raster.Height,
                    averageLuminance = pixelCount > 0 ? Math.Round(lumaSum / pixelCount, 2) : 0,
                }));
            }));

        RegisterTool(new AutomationToolDefinition(
            "image_read_as_mcp_image",
            "image",
            "Reads a PNG/JPEG image from disk and returns it as an MCP base64 image block so multimodal AI agents can visually inspect previews or renders.",
            AutomationJson.Schema(p => p["path"] = AutomationJson.Prop("string", "Path to image file (max 10 MB)."), "path"),
            (args, _) =>
            {
                string path = Path.GetFullPath(AutomationJson.RequireString(args, "path"));
                FileInfo fi = new(path);
                if (!fi.Exists)
                {
                    return Task.FromResult(AutomationToolResult.Fail($"File not found: {path}", "file_not_found"));
                }

                if (fi.Length > 10 * 1024 * 1024)
                {
                    return Task.FromResult(AutomationToolResult.Fail("Image exceeds 10 MB limit for inline transfer.", "file_too_large"));
                }

                string ext = fi.Extension.ToLowerInvariant();
                string mime = ext switch
                {
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".gif" => "image/gif",
                    ".bmp" => "image/bmp",
                    _ => "image/png",
                };
                string base64 = Convert.ToBase64String(File.ReadAllBytes(path));
                return Task.FromResult(AutomationToolResult.Ok(
                    new { path, mimeType = mime, bytes = fi.Length },
                    extraContent: [AutomationContentBlock.FromImage(base64, mime)]));
            }));
    }

    private void RegisterJobTools()
    {
        RegisterTool(new AutomationToolDefinition(
            "jobs_list",
            "jobs",
            "Lists all running, completed, cancelled, and failed background jobs with live progress and recent logs.",
            AutomationJson.Schema(),
            (_, _) => Task.FromResult(AutomationToolResult.Ok(new { jobs = Jobs.ListJobs() }))));

        RegisterTool(new AutomationToolDefinition(
            "jobs_get",
            "jobs",
            "Returns full status, progress fraction, output path, and logs for a specific background job.",
            AutomationJson.Schema(p => p["jobId"] = AutomationJson.Prop("string", "Job identifier."), "jobId"),
            (args, _) =>
            {
                string jobId = AutomationJson.RequireString(args, "jobId");
                AutomationJobSnapshot? job = Jobs.GetJob(jobId);
                return Task.FromResult(job is null
                    ? AutomationToolResult.Fail($"Job '{jobId}' not found.", "job_not_found")
                    : AutomationToolResult.Ok(job));
            }));

        RegisterTool(new AutomationToolDefinition(
            "jobs_cancel",
            "jobs",
            "Requests cancellation of a running background job.",
            AutomationJson.Schema(p => p["jobId"] = AutomationJson.Prop("string", "Job identifier."), "jobId"),
            (args, _) =>
            {
                string jobId = AutomationJson.RequireString(args, "jobId");
                bool cancelled = Jobs.CancelJob(jobId);
                return Task.FromResult(AutomationToolResult.Ok(new { jobId, cancelled }));
            }));
    }

    private void RegisterCoreResources()
    {
        RegisterResource(new AutomationResourceDefinition(
            "disc://system/info",
            "System Information",
            "Disc Image Studio runtime version, platform, capabilities, and loaded disc modules.",
            "application/json",
            async ct =>
            {
                AutomationToolResult res = await InvokeToolAsync("system_info", new JsonObject(), ct).ConfigureAwait(false);
                return JsonSerializer.Serialize(res.StructuredData, AutomationJson.Options);
            }));

        RegisterResource(new AutomationResourceDefinition(
            "disc://modules/catalog",
            "Optical Disc Modules Catalog",
            "Complete schema of all CD, DVD, and Blu-ray commands and options.",
            "application/json",
            async ct =>
            {
                AutomationToolResult res = await InvokeToolAsync("modules_list", new JsonObject(), ct).ConfigureAwait(false);
                return JsonSerializer.Serialize(res.StructuredData, AutomationJson.Options);
            }));

        RegisterResource(new AutomationResourceDefinition(
            "disc://presets/all",
            "All Disc Presets",
            "All built-in and user-defined CD, DVD, and Blu-ray geometry presets.",
            "application/json",
            async ct =>
            {
                AutomationToolResult res = await InvokeToolAsync("presets_list", new JsonObject(), ct).ConfigureAwait(false);
                return JsonSerializer.Serialize(res.StructuredData, AutomationJson.Options);
            }));

        RegisterResource(new AutomationResourceDefinition(
            "disc://jobs/all",
            "Background Jobs",
            "All active and completed background disc generation and burning jobs.",
            "application/json",
            _ => Task.FromResult(JsonSerializer.Serialize(new { jobs = Jobs.ListJobs() }, AutomationJson.Options))));
    }

    private void RegisterCorePrompts()
    {
        RegisterPrompt(new AutomationPromptDefinition(
            "design_and_generate_disc",
            "Guided workflow for creating a disc project, adding artwork layers, configuring tone & geometry, previewing, and generating the final disc image.",
            [
                new("family", "Target disc family: cd, dvd, or bd", Required: true),
                new("imagePath", "Source artwork image path", Required: true),
                new("outputPath", "Output image path (.iso, .wav, .raw)", Required: true),
            ],
            args =>
            {
                string family = AutomationJson.GetString(args, "family") ?? "dvd";
                string imagePath = AutomationJson.GetString(args, "imagePath") ?? "<image.png>";
                string outputPath = AutomationJson.GetString(args, "outputPath") ?? "<output.iso>";
                return $"""
                Complete a full Disc Image Studio workflow for a {family.ToUpperInvariant()} disc:
                1. Call `presets_list` with family='{family}' to choose an accurate geometry preset.
                2. Call `project_create` to create a .discproj file with that preset.
                3. Call `project_layer_add` with imagePath='{imagePath}' and adjust scale/rotation/translation if needed.
                4. Call `project_update_tone` to configure photo dithering (e.g., ditherStrength=0.75, brightness=0).
                5. Call `project_compose_image` and inspect the composed artwork with `image_read_as_mcp_image`.
                6. Call `project_generate_disc` with outputPath='{outputPath}' (use async=true for large discs and poll `jobs_get`).
                """;
            }));

        RegisterPrompt(new AutomationPromptDefinition(
            "hybrid_data_and_art_disc",
            "Guided workflow for creating a hybrid optical disc that stores readable files alongside visible surface artwork.",
            [
                new("family", "Disc family: cd, dvd, or bd", Required: true),
                new("dataDirectory", "Folder of data files to include", Required: true),
                new("imagePath", "Surface artwork image path", Required: true),
            ],
            args =>
            {
                string family = AutomationJson.GetString(args, "family") ?? "dvd";
                string dataDir = AutomationJson.GetString(args, "dataDirectory") ?? "<data_folder>";
                string img = AutomationJson.GetString(args, "imagePath") ?? "<art.png>";
                return $"""
                Build a hybrid {family.ToUpperInvariant()} disc combining readable files from '{dataDir}' with visible artwork from '{img}':
                1. Inspect built-in presets via `presets_list`.
                2. Create a project with `project_create` and attach the artwork via `project_layer_add`.
                3. Configure hybrid storage via `project_update_outputs` (set dataDirectory='{dataDir}', volumeLabel, and filesAtOuterRing).
                4. Run `project_generate_disc` to build the hybrid ISO image.
                """;
            }));
    }

    private async Task<AutomationToolResult> ExecuteModuleCommandAsync(
        string command,
        List<string> cliArgs,
        bool runAsync,
        CancellationToken ct)
    {
        DiscJobRequest request = new(command, cliArgs);
        IOpticalDiscModule module = _catalog.Resolve(request.Command);

        if (runAsync)
        {
            AutomationJobSnapshot snapshot = Jobs.StartBackgroundJob(
                $"{module.Descriptor.DisplayName}: {command}",
                command,
                async (handle, jobCt) =>
                {
                    Progress<DiscJobProgress> progress = new(p =>
                        handle.ReportProgress(p.Stage, p.Message, p.Fraction));
                    DiscJobResult res = await module.ExecuteAsync(request, progress, jobCt).ConfigureAwait(false);
                    if (!res.Succeeded)
                    {
                        throw new InvalidOperationException(res.Summary ?? $"Command '{command}' exited with code {res.ExitCode}.");
                    }

                    return (res.OutputPath, res.Summary);
                });

            return AutomationToolResult.Ok(new
            {
                started = true,
                job = snapshot,
            });
        }

        List<string> progressLog = [];
        Progress<DiscJobProgress> syncProgress = new(p =>
        {
            if (!string.IsNullOrWhiteSpace(p.Message))
            {
                progressLog.Add(p.Message);
            }
        });

        DiscJobResult result = await module.ExecuteAsync(request, syncProgress, ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return AutomationToolResult.Fail(
                result.Summary ?? $"Command '{command}' exited with code {result.ExitCode}.",
                "command_failed",
                new { result.ExitCode, result.ModuleId, result.Command, logs = progressLog.TakeLast(30) });
        }

        return AutomationToolResult.Ok(new
        {
            succeeded = true,
            result.ModuleId,
            result.Command,
            result.ExitCode,
            result.OutputPath,
            result.Summary,
            logs = progressLog.TakeLast(30),
        });
    }

    private static string MapCommandToToolName(OpticalDiscFamily family, string commandName)
    {
        string normalized = commandName.Replace('-', '_');
        return family switch
        {
            OpticalDiscFamily.Dvd when !normalized.StartsWith("dvd_", StringComparison.OrdinalIgnoreCase) => "dvd_" + normalized,
            _ => normalized,
        };
    }

    private static JsonObject BuildCommandSchema(DiscCommandDescriptor cmd)
    {
        List<string> required = [];
        return AutomationJson.Schema(
            p =>
            {
                foreach (DiscOptionDefinition opt in cmd.Options)
                {
                    string jsonType = opt.ValueType switch
                    {
                        DiscOptionValueType.Integer => "integer",
                        DiscOptionValueType.Decimal => "number",
                        DiscOptionValueType.Boolean => "boolean",
                        _ => "string",
                    };
                    string desc = opt.Unit is not null ? $"{opt.DisplayName} ({opt.Unit})" : opt.DisplayName;
                    p[opt.Name] = AutomationJson.Prop(jsonType, desc, opt.Choices?.ToArray(), opt.DefaultValue);
                    if (opt.Required)
                    {
                        required.Add(opt.Name);
                    }
                }

                p["extraArgs"] = AutomationJson.ArrayProp("string", "Optional extra CLI arguments passed directly to the engine.");
                p["async"] = AutomationJson.Prop("boolean", "Run as a background job and return jobId immediately.", defaultValue: false);
            },
            required.ToArray());
    }

    private static (string Command, List<string> Args) BuildProjectGenerationCommand(
        ProjectDocument doc,
        string compositePngPath,
        string outputPath)
    {
        ToneProfile tone = doc.Tone ?? ToneProfile.LegacyBinary;
        List<string> args = [];

        if (doc.IsCd)
        {
            args.AddRange([
                "--input", compositePngPath,
                "--output", outputPath,
                "--r0", Fmt(doc.Geometry.InnerRadiusMm),
                "--r1", Fmt(doc.Geometry.OuterRadiusMm),
                "--sectors", doc.Geometry.Sectors.ToString(CultureInfo.InvariantCulture),
                "--pitch-linear", Fmt(doc.Geometry.PitchLinear),
                "--pitch-quadratic", Fmt(doc.Geometry.PitchQuadratic),
                "--pitch-cubic", Fmt(doc.Geometry.PitchCubic),
                "--interleave", doc.Outputs.Interleave ? "true" : "false",
                "--cue", doc.Outputs.WriteCue ? "true" : "false",
                "--tone-dither", Fmt(tone.DitherStrength),
                "--tone-levels", tone.Levels.ToString(CultureInfo.InvariantCulture),
                "--tone-brightness", Fmt(tone.Brightness),
                "--tone-gamma", tone.SrgbLinearization ? "true" : "false",
            ]);
            if (doc.Geometry.UsableSectors.HasValue)
            {
                args.AddRange(["--usable-sectors", doc.Geometry.UsableSectors.Value.ToString(CultureInfo.InvariantCulture)]);
            }

            if (!string.IsNullOrWhiteSpace(doc.Outputs.DataDirectory))
            {
                args.AddRange([
                    "--data-dir", doc.Outputs.DataDirectory,
                    "--volume-label", string.IsNullOrWhiteSpace(doc.Outputs.VolumeLabel) ? "CD_IMAGE" : doc.Outputs.VolumeLabel,
                    "--file-position", doc.Outputs.FilesAtOuterRing ? "outer" : "inner",
                ]);
            }

            return ("cd-generate", args);
        }

        if (doc.IsBluRay)
        {
            args.AddRange([
                "--input", compositePngPath,
                "--output", outputPath,
                "--r0", Fmt(doc.Geometry.InnerRadiusMm),
                "--r1", Fmt(doc.Geometry.OuterRadiusMm),
                "--total-sectors", doc.Geometry.Sectors.ToString(CultureInfo.InvariantCulture),
                "--pitch-linear", Fmt(doc.Geometry.PitchLinear),
                "--pitch-quadratic", Fmt(doc.Geometry.PitchQuadratic),
                "--pitch-cubic", Fmt(doc.Geometry.PitchCubic),
                "--invert", (doc.BluRay?.InvertMapping ?? false) ? "true" : "false",
                "--tone-dither", Fmt(tone.DitherStrength),
                "--tone-levels", "2",
                "--tone-brightness", Fmt(tone.Brightness),
                "--tone-gamma", tone.SrgbLinearization ? "true" : "false",
            ]);
            if (doc.Geometry.UsableSectors.HasValue)
            {
                args.AddRange(["--usable-sectors", doc.Geometry.UsableSectors.Value.ToString(CultureInfo.InvariantCulture)]);
            }

            if (!string.IsNullOrWhiteSpace(doc.Outputs.DataDirectory))
            {
                args.AddRange([
                    "--data-dir", doc.Outputs.DataDirectory,
                    "--volume-label", string.IsNullOrWhiteSpace(doc.Outputs.VolumeLabel) ? "BD_IMAGE" : doc.Outputs.VolumeLabel,
                    "--file-position", doc.Outputs.FilesAtOuterRing ? "outer" : "inner",
                ]);
            }

            return ("bd-generate", args);
        }

        // DVD
        args.AddRange([
            "--image", compositePngPath,
            "--iso-output", outputPath,
            "--r0", Fmt(doc.Geometry.InnerRadiusMm),
            "--r1", Fmt(doc.Geometry.OuterRadiusMm),
            "--total-sectors", doc.Geometry.Sectors.ToString(CultureInfo.InvariantCulture),
            "--pitch-linear", Fmt(doc.Geometry.PitchLinear),
            "--pitch-quadratic", Fmt(doc.Geometry.PitchQuadratic),
            "--pitch-cubic", Fmt(doc.Geometry.PitchCubic),
            "--tone-dither", Fmt(tone.DitherStrength),
            "--tone-brightness", Fmt(tone.Brightness),
            "--tone-gamma", tone.SrgbLinearization ? "true" : "false",
        ]);
        if (doc.Geometry.UsableSectors.HasValue)
        {
            args.AddRange(["--fill-sectors", doc.Geometry.UsableSectors.Value.ToString(CultureInfo.InvariantCulture)]);
        }

        if (!string.IsNullOrWhiteSpace(doc.Outputs.DataDirectory))
        {
            args.AddRange([
                "--data-dir", doc.Outputs.DataDirectory,
                "--volume-label", string.IsNullOrWhiteSpace(doc.Outputs.VolumeLabel) ? "DVD_IMAGE" : doc.Outputs.VolumeLabel,
                "--file-position", doc.Outputs.FilesAtOuterRing ? "outer" : "inner",
            ]);
        }

        if (doc.Outputs.DvdReadCompatibility)
        {
            args.AddRange(["--read-compatibility", "true"]);
            if (!string.IsNullOrWhiteSpace(doc.Outputs.DvdReadCompatibilityMode))
            {
                args.AddRange(["--read-compatibility-mode", doc.Outputs.DvdReadCompatibilityMode]);
            }
        }

        return ("solve", args);
    }

    private static ProjectGeometry ResolveDefaultGeometry(string family, string? presetId)
    {
        DiscPresetJsonDocument builtIn = DiscPresetJsonStore.LoadBuiltIn();
        if (!string.IsNullOrWhiteSpace(presetId))
        {
            if (family == "cd")
            {
                CdDiscPresetDefinition? p = builtIn.CdPresets.FirstOrDefault(x => x.Id.Equals(presetId, StringComparison.OrdinalIgnoreCase));
                if (p is not null)
                {
                    return new ProjectGeometry(p.InnerRadiusMm, p.OuterRadiusMm, p.Sectors, p.PitchLinear, p.PitchQuadratic, p.PitchCubic, p.UsableSectors);
                }
            }
            else if (family == "dvd")
            {
                DvdDiscPresetDefinition? p = builtIn.DvdPresets.FirstOrDefault(x => x.Id.Equals(presetId, StringComparison.OrdinalIgnoreCase));
                if (p is not null)
                {
                    return new ProjectGeometry(p.InnerRadiusMm, p.OuterRadiusMm, p.TotalSectors, p.PitchLinear, p.PitchQuadratic, p.PitchCubic, p.UsableSectors);
                }
            }
            else if (family == "bd")
            {
                BluRayDiscPresetDefinition? p = (builtIn.BluRayPresets ?? []).FirstOrDefault(x => x.Id.Equals(presetId, StringComparison.OrdinalIgnoreCase));
                if (p is not null)
                {
                    return new ProjectGeometry(p.InnerRadiusMm, p.OuterRadiusMm, p.TotalSectors, p.PitchLinear, p.PitchQuadratic, p.PitchCubic, p.UsableSectors);
                }
            }
        }

        return family switch
        {
            "cd" => new ProjectGeometry(24.5, 56.8, 359_849),
            "bd" => new ProjectGeometry(24.0, 58.0, ProjectDocument.BluRaySectorsPerLayer),
            _ => new ProjectGeometry(24.0, 58.0, 2_295_104),
        };
    }

    private static string Fmt(double value) => value.ToString("G17", CultureInfo.InvariantCulture);

    private static string ToCamelCase(string kebab)
    {
        string[] parts = kebab.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 1)
        {
            return kebab;
        }

        return parts[0] + string.Concat(parts.Skip(1).Select(s => char.ToUpperInvariant(s[0]) + s[1..]));
    }
}
