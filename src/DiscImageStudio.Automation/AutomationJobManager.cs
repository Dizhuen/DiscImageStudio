using System.Collections.Concurrent;

namespace DiscImageStudio.Automation;

public sealed class AutomationJobHandle
{
    private readonly object _lock = new();
    private readonly List<string> _logs = [];
    private const int MaxLogEntries = 200;

    internal AutomationJobHandle(string jobId, string name, string command, CancellationTokenSource cts)
    {
        JobId = jobId;
        Name = name;
        Command = command;
        Cancellation = cts;
        StartedUtc = DateTimeOffset.UtcNow;
        Status = "running";
    }

    public string JobId { get; }
    public string Name { get; }
    public string Command { get; }
    public CancellationTokenSource Cancellation { get; }
    public DateTimeOffset StartedUtc { get; }

    public string Status { get; private set; }
    public double? ProgressFraction { get; private set; }
    public string? Stage { get; private set; }
    public string? Message { get; private set; }
    public string? OutputPath { get; private set; }
    public string? Error { get; private set; }
    public DateTimeOffset? CompletedUtc { get; private set; }

    public void ReportProgress(string? stage, string? message, double? fraction = null)
    {
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(stage))
            {
                Stage = stage;
            }

            if (!string.IsNullOrWhiteSpace(message))
            {
                Message = message;
                AppendLogLocked($"[{DateTimeOffset.UtcNow:HH:mm:ss}] {message}");
            }

            if (fraction.HasValue && double.IsFinite(fraction.Value))
            {
                ProgressFraction = Math.Clamp(fraction.Value, 0.0, 1.0);
            }
        }
    }

    public void AppendLog(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        lock (_lock)
        {
            AppendLogLocked($"[{DateTimeOffset.UtcNow:HH:mm:ss}] {line}");
        }
    }

    internal void MarkCompleted(string? outputPath, string? summary)
    {
        lock (_lock)
        {
            Status = "completed";
            ProgressFraction = 1.0;
            OutputPath = outputPath ?? OutputPath;
            if (!string.IsNullOrWhiteSpace(summary))
            {
                Message = summary;
                AppendLogLocked($"[{DateTimeOffset.UtcNow:HH:mm:ss}] Completed: {summary}");
            }

            CompletedUtc = DateTimeOffset.UtcNow;
        }
    }

    internal void MarkCancelled()
    {
        lock (_lock)
        {
            Status = "cancelled";
            Message = "Cancelled by request.";
            AppendLogLocked($"[{DateTimeOffset.UtcNow:HH:mm:ss}] Cancelled.");
            CompletedUtc = DateTimeOffset.UtcNow;
        }
    }

    internal void MarkFailed(Exception exception)
    {
        lock (_lock)
        {
            Status = "failed";
            Error = exception.Message;
            Message = exception.Message;
            AppendLogLocked($"[{DateTimeOffset.UtcNow:HH:mm:ss}] ERROR: {exception.Message}");
            CompletedUtc = DateTimeOffset.UtcNow;
        }
    }

    public AutomationJobSnapshot ToSnapshot()
    {
        lock (_lock)
        {
            return new AutomationJobSnapshot(
                JobId,
                Name,
                Command,
                Status,
                ProgressFraction,
                Stage,
                Message,
                OutputPath,
                Error,
                StartedUtc,
                CompletedUtc,
                _logs.ToArray());
        }
    }

    private void AppendLogLocked(string entry)
    {
        _logs.Add(entry);
        if (_logs.Count > MaxLogEntries)
        {
            _logs.RemoveAt(0);
        }
    }
}

public sealed class AutomationJobManager : IDisposable
{
    private readonly ConcurrentDictionary<string, AutomationJobHandle> _jobs = new(StringComparer.OrdinalIgnoreCase);

    public AutomationJobSnapshot StartBackgroundJob(
        string name,
        string command,
        Func<AutomationJobHandle, CancellationToken, Task<(string? OutputPath, string? Summary)>> work)
    {
        string id = Guid.NewGuid().ToString("N")[..12];
        CancellationTokenSource cts = new();
        AutomationJobHandle handle = new(id, name, command, cts);
        _jobs[id] = handle;

        _ = Task.Run(async () =>
        {
            try
            {
                (string? outputPath, string? summary) = await work(handle, cts.Token).ConfigureAwait(false);
                handle.MarkCompleted(outputPath, summary);
            }
            catch (OperationCanceledException)
            {
                handle.MarkCancelled();
            }
            catch (Exception ex)
            {
                handle.MarkFailed(ex);
            }
        });

        return handle.ToSnapshot();
    }

    public IReadOnlyList<AutomationJobSnapshot> ListJobs()
        => _jobs.Values
            .OrderByDescending(j => j.StartedUtc)
            .Select(j => j.ToSnapshot())
            .ToArray();

    public AutomationJobSnapshot? GetJob(string jobId)
        => _jobs.TryGetValue(jobId, out AutomationJobHandle? handle) ? handle.ToSnapshot() : null;

    public bool CancelJob(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out AutomationJobHandle? handle))
        {
            return false;
        }

        try
        {
            handle.Cancellation.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        foreach (AutomationJobHandle job in _jobs.Values)
        {
            try
            {
                job.Cancellation.Cancel();
                job.Cancellation.Dispose();
            }
            catch
            {
                // Best-effort cleanup on shutdown.
            }
        }
    }
}
