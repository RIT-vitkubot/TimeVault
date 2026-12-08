namespace TimeVault.Core.Config;

public enum RunResult { None, Success, NoChanges, Warning, Failed, Cancelled }

/// <summary>Runtime state of a job, persisted by the service (state.json) and shown in the UI.</summary>
public sealed class JobState
{
    public string JobId { get; set; } = "";
    public DateTime? LastAttemptUtc { get; set; }
    public DateTime? LastSuccessUtc { get; set; }
    public RunResult LastResult { get; set; }
    public string? LastMessage { get; set; }

    // Live values (not meaningful after restart)
    public bool Running { get; set; }
    public double Progress { get; set; }
    public string? CurrentItem { get; set; }
    public DateTime? NextRunUtc { get; set; }
    /// <summary>Set when the job is due but a run condition is not satisfied.</summary>
    public string? WaitingReason { get; set; }
}

public sealed class ServiceState
{
    public Dictionary<string, JobState> Jobs { get; set; } = new();

    public JobState For(string jobId)
    {
        if (!Jobs.TryGetValue(jobId, out var s)) Jobs[jobId] = s = new JobState { JobId = jobId };
        return s;
    }
}
