using System.IO;
using System.Text.Json.Nodes;
using DiscImageStudio.Automation;
using DiscImageStudio.Burning;

namespace DiscImageStudio.Services;

/// <summary>
/// Windows IMAPI2 optical drive probing and disc burning bridge for AI automation (MCP &amp; REST API).
/// Available in both headless CLI/MCP mode (<c>DiscImageStudio.exe mcp|api</c>) and live GUI mode.
/// </summary>
internal class WindowsBurnAutomationBridge : IAutomationBridge
{
    private readonly IOpticalDiscBurner _burner;
    private readonly IOpticalDriveProbe _probe;

    public WindowsBurnAutomationBridge(
        IOpticalDiscBurner? burner = null,
        IOpticalDriveProbe? probe = null)
    {
        _burner = burner ?? new WindowsImapiBurner();
        _probe = probe ?? new ImapiOpticalDriveProbe();
    }

    public virtual string ModeName => "windows-headless-imapi2";

    public virtual IReadOnlyList<string> Capabilities =>
    [
        "cd-engine",
        "dvd-engine",
        "bluray-engine",
        "projects-and-layers",
        "presets",
        "calibration",
        "windows-imapi2-burning",
    ];

    public virtual void RegisterTools(AutomationToolRegistry registry)
    {
        registry.RegisterTool(new AutomationToolDefinition(
            "burn_list_drives",
            "burning",
            "Lists all Windows IMAPI2 optical disc recorders with their device ID, display name, and drive letters.",
            AutomationJson.Schema(),
            async (_, ct) =>
            {
                IReadOnlyList<OpticalBurnDevice> devices = await _burner.GetDevicesAsync(ct).ConfigureAwait(false);
                return AutomationToolResult.Ok(new
                {
                    count = devices.Count,
                    drives = devices.Select(d => new
                    {
                        d.Id,
                        d.DisplayName,
                        d.VolumePaths,
                    }).ToArray(),
                });
            }));

        registry.RegisterTool(new AutomationToolDefinition(
            "burn_probe_drive",
            "burning",
            "Probes an optical drive and its currently inserted disc (media family, profile, state, erasable, total/usable/free sectors, manufacturer, ATIP, supported speeds).",
            AutomationJson.Schema(p =>
            {
                p["deviceId"] = AutomationJson.Prop("string", "Optional IMAPI2 device ID. Omit to probe the first detected drive.");
            }),
            async (args, ct) =>
            {
                string? deviceId = AutomationJson.GetString(args, "deviceId");
                OpticalDriveProbeResult result = await _probe.ProbeAsync(deviceId, ct).ConfigureAwait(false);
                return AutomationToolResult.Ok(new
                {
                    drives = result.Drives,
                    selectedDrive = result.Drive,
                    media = result.Media,
                });
            }));

        registry.RegisterTool(new AutomationToolDefinition(
            "burn_get_write_speeds",
            "burning",
            "Lists supported write speeds (sectors/sec, multiplier X, MB/s) for a specific optical drive and media kind.",
            AutomationJson.Schema(
                p =>
                {
                    p["deviceId"] = AutomationJson.Prop("string", "IMAPI2 device ID from burn_list_drives.");
                    p["mediaKind"] = AutomationJson.Prop("string", "Target burn media kind.", ["CdAudio", "CdData", "DvdData", "BluRayData"], "DvdData");
                },
                "deviceId"),
            async (args, ct) =>
            {
                string deviceId = AutomationJson.RequireString(args, "deviceId");
                string kindText = AutomationJson.GetString(args, "mediaKind") ?? "DvdData";
                OpticalBurnMediaKind mediaKind = Enum.Parse<OpticalBurnMediaKind>(kindText, ignoreCase: true);
                IReadOnlyList<OpticalWriteSpeed> speeds = await _burner.GetSupportedWriteSpeedsAsync(deviceId, mediaKind, ct).ConfigureAwait(false);
                return AutomationToolResult.Ok(new
                {
                    deviceId,
                    mediaKind = mediaKind.ToString(),
                    speeds = speeds.Select(s => new
                    {
                        s.SectorsPerSecond,
                        s.RotationTypeIsPureCav,
                        multiplierX = Math.Round(s.GetMultiplier(mediaKind), 2),
                        megabytesPerSecond = Math.Round(s.GetMegabytesPerSecond(mediaKind), 2),
                    }).ToArray(),
                });
            }));

        registry.RegisterTool(new AutomationToolDefinition(
            "burn_disc_image",
            "burning",
            "Burns an image file (.iso, .wav, .raw) to an optical drive via Windows IMAPI2 as a tracked background job. Requires confirmBurn=true as a physical media safety guard.",
            AutomationJson.Schema(
                p =>
                {
                    p["deviceId"] = AutomationJson.Prop("string", "Target optical recorder ID from burn_list_drives.");
                    p["imagePath"] = AutomationJson.Prop("string", "Absolute path to .iso (CdData/DvdData/BluRayData) or .wav/.raw (CdAudio).");
                    p["mediaKind"] = AutomationJson.Prop("string", "Burn media kind.", ["CdAudio", "CdData", "DvdData", "BluRayData"]);
                    p["confirmBurn"] = AutomationJson.Prop("boolean", "Safety confirmation: MUST be true to write to physical optical media.");
                    p["writeSpeedSectorsPerSecond"] = AutomationJson.Prop("integer", "Optional write speed in sectors/sec from burn_get_write_speeds.");
                    p["overwriteRewritableMedia"] = AutomationJson.Prop("boolean", "Allow overwriting formatted rewritable media (DVD±RW / CD-RW).", defaultValue: false);
                    p["ejectOnSuccess"] = AutomationJson.Prop("boolean", "Eject tray after burn completes.", defaultValue: true);
                },
                "deviceId", "imagePath", "mediaKind", "confirmBurn"),
            (args, _) =>
            {
                bool confirmed = AutomationJson.GetBool(args, "confirmBurn") ?? false;
                if (!confirmed)
                {
                    return Task.FromResult(AutomationToolResult.Fail(
                        "Physical disc burning requires explicit confirmBurn=true.",
                        "burn_confirmation_required"));
                }

                string deviceId = AutomationJson.RequireString(args, "deviceId");
                string imagePath = Path.GetFullPath(AutomationJson.RequireString(args, "imagePath"));
                if (!File.Exists(imagePath))
                {
                    return Task.FromResult(AutomationToolResult.Fail($"Image file not found: {imagePath}", "file_not_found"));
                }

                OpticalBurnMediaKind mediaKind = Enum.Parse<OpticalBurnMediaKind>(
                    AutomationJson.RequireString(args, "mediaKind"), ignoreCase: true);
                int? speedSps = AutomationJson.GetInt(args, "writeSpeedSectorsPerSecond");
                bool overwriteRw = AutomationJson.GetBool(args, "overwriteRewritableMedia") ?? false;
                bool eject = AutomationJson.GetBool(args, "ejectOnSuccess") ?? true;

                long fileLength = new FileInfo(imagePath).Length;
                int headerSkip = mediaKind == OpticalBurnMediaKind.CdAudio
                    && Path.GetExtension(imagePath).Equals(".wav", StringComparison.OrdinalIgnoreCase)
                    ? 44
                    : 0;
                long contentLength = fileLength - headerSkip;
                if (contentLength <= 0)
                {
                    return Task.FromResult(AutomationToolResult.Fail("Image file is empty or invalid.", "invalid_image"));
                }

                OpticalWriteSpeed? writeSpeed = speedSps.HasValue ? new OpticalWriteSpeed(speedSps.Value, false) : null;

                AutomationJobSnapshot job = registry.Jobs.StartBackgroundJob(
                    $"Burn {mediaKind}: {Path.GetFileName(imagePath)}",
                    "burn_disc_image",
                    async (handle, jobCt) =>
                    {
                        OpticalBurnRequest request = new(
                            deviceId,
                            mediaKind,
                            contentLength,
                            (outputStream, streamCt) =>
                            {
                                using FileStream input = File.OpenRead(imagePath);
                                if (headerSkip > 0)
                                {
                                    input.Seek(headerSkip, SeekOrigin.Begin);
                                }

                                byte[] buffer = new byte[1024 * 1024];
                                long remaining = contentLength;
                                while (remaining > 0)
                                {
                                    streamCt.ThrowIfCancellationRequested();
                                    int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                                    if (read <= 0)
                                    {
                                        break;
                                    }

                                    outputStream.Write(buffer, 0, read);
                                    remaining -= read;
                                }
                            },
                            WriteSpeed: writeSpeed,
                            OverwriteRewritableMedia: overwriteRw)
                        {
                            EjectOnSuccess = eject,
                            ConfirmCdRwErase = () => overwriteRw,
                            ConfirmDvdDataLoss = _ => overwriteRw,
                        };

                        Progress<OpticalBurnProgress> progress = new(p =>
                            handle.ReportProgress(p.Stage, p.Message, p.Fraction));

                        OpticalBurnResult result = await _burner.BurnAsync(request, progress, jobCt).ConfigureAwait(false);
                        return (imagePath, $"Burned {result.BytesWritten:N0} bytes in {result.Elapsed:g}.");
                    });

                return Task.FromResult(AutomationToolResult.Ok(new { started = true, job }));
            }));
    }

    public virtual void RegisterResources(AutomationToolRegistry registry)
    {
        // No extra resources in headless IMAPI2 mode.
    }
}
