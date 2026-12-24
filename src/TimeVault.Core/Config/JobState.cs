namespace TimeVault.Core.Config;

public enum RunResult { None, Success, NoChanges, Warning, Failed, Cancelled }

/// <summary>Per-target facts about a job, refreshed after each run against that target.</summary>
public sealed class TargetRunState
{
    public string TargetId { get; set; } = "";
    public DateTime? LastSuccessUtc { get; set; }
    public RunResult LastResult { get; set; }
    public string? LastMessage { get; set; }
    /// <summary>Total size of the source data in the last backup.</summary>
    public long SourceBytes { get; set; }
    public int SourceFiles { get; set; }
    /// <summary>Space used by this job on the target (timeline: all snapshots after dedup + compression).</summary>
    public long StoredBytes { get; set; }
    public int SnapshotCount { get; set; }
    public long? TargetFreeBytes { get; set; }
    /// <summary>Address used for the last run when it was not the main one (fallback), otherwise null.</summary>
    public string? LastAddressUsed { get; set; }
    public long? TargetTotalBytes { get; set; }
    public DateTime? LastVerifyUtc { get; set; }
    public RunResult LastVerifyResult { get; set; }
    public string? LastVerifyMessage { get; set; }
}

/// <summary>Runtime state of a job, persisted by the service (state.json) and shown in the UI.</summary>
public sealed class JobState
{
    public string JobId { get; set; } = "";
    public DateTime? LastAttemptUtc { get; set; }
    public DateTime? LastSuccessUtc { get; set; }
    /// <summary>When the user last cancelled a run – the schedule then waits for the next regular slot.</summary>
    public DateTime? LastCancelUtc { get; set; }
    public RunResult LastResult { get; set; }
    public string? LastMessage { get; set; }
    public List<TargetRunState> Targets { get; set; } = new();

    // Live values (not meaningful after restart)
    public bool Running { get; set; }
    public double Progress { get; set; }
    public string? CurrentItem { get; set; }
    /// <summary>Which target is being written right now (multi-target jobs).</summary>
    public string? CurrentTargetId { get; set; }
    public double? BytesPerSecond { get; set; }
    public DateTime? NextRunUtc { get; set; }
    /// <summary>Set when the job is due but a run condition is not satisfied.</summary>
    public string? WaitingReason { get; set; }

    public TargetRunState ForTarget(string targetId)
    {
        var t = Targets.FirstOrDefault(x => x.TargetId == targetId);
        if (t == null) Targets.Add(t = new TargetRunState { TargetId = targetId });
        return t;
    }
}

public sealed class ServiceState
{
    public Dictionary<string, JobState> Jobs { get; set; } = new();
    /// <summary>Scheduled backups are paused until this time (forced runs still work). DateTime.MaxValue = until resumed.</summary>
    public DateTime? PausedUntilUtc { get; set; }

    public JobState For(string jobId)
    {
        if (!Jobs.TryGetValue(jobId, out var s)) Jobs[jobId] = s = new JobState { JobId = jobId };
        return s;
    }
}

public enum RunKind { Backup, Verify, Restore }

/// <summary>One line of the run history (history.jsonl) – feeds the dashboard charts.</summary>
public sealed class RunRecord
{
    public DateTime StartedUtc { get; set; }
    public double DurationSeconds { get; set; }
    public RunKind Kind { get; set; }
    public string JobId { get; set; } = "";
    public string JobName { get; set; } = "";
    public string? TargetId { get; set; }
    public RunResult Result { get; set; }
    public string Message { get; set; } = "";
    public int Added { get; set; }
    public int Modified { get; set; }
    public int Deleted { get; set; }
    public long SourceBytes { get; set; }
    /// <summary>Bytes written to the target in this run.</summary>
    public long WrittenBytes { get; set; }
    /// <summary>Total space used on the target after the run.</summary>
    public long StoredBytes { get; set; }
    public string? SnapshotId { get; set; }
    /// <summary>First warnings of the run (the full count is in the message).</summary>
    public List<string>? Warnings { get; set; }
}
