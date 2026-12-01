using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TunarrMcp.Server.Shaping;
using TunarrMcp.Tunarr;

namespace TunarrMcp.Server.Tools;

/// <param name="Task">The task's id.</param>
public sealed record RunTaskResult(string Task, string? Description, string Note);

[McpServerToolType]
public sealed class SystemTools(TunarrClient tunarr, TimeProvider clock)
{
    [McpServerTool(Name = "system_status", Title = "Tunarr system status", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Tunarr's version, any failing health checks, the state of its scheduled tasks (library scans, guide rebuilds, backups; run_task starts one now) and how far ahead the TV guide is built.")]
    public async Task<SystemStatus> SystemStatus(CancellationToken cancellationToken)
    {
        var version = tunarr.GetVersionAsync(cancellationToken);
        var health = tunarr.GetHealthAsync(cancellationToken);
        var tasks = tunarr.GetTasksAsync(cancellationToken);
        var guide = tunarr.GetGuideStatusAsync(cancellationToken);
        await Task.WhenAll(version, health, tasks, guide).ConfigureAwait(false);

        return SystemStatusShape.From(await version.ConfigureAwait(false), await health.ConfigureAwait(false),
            await tasks.ConfigureAwait(false), await guide.ConfigureAwait(false), clock);
    }

    [McpServerTool(Name = "run_task", Title = "Run a Tunarr task", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        Runs one of Tunarr's background tasks now instead of waiting for its schedule: for example UpdateXmlTvTask
        rebuilds the TV guide, ScanLibrariesTask scans every library, SyncCollectionsTask syncs media server
        collections and BackupTask makes a backup. system_status lists the tasks, what each does and when it last ran.
        The task runs in Tunarr's background; system_status shows it running, then its new last run time.
        """)]
    public async Task<RunTaskResult> RunTask(
        [Description("Task id from system_status, e.g. UpdateXmlTvTask.")] string task,
        CancellationToken cancellationToken = default)
    {
        var tasks = await tunarr.GetTasksAsync(cancellationToken).ConfigureAwait(false);
        var match = NameMatch.Find(tasks, t => t.Id, task) ?? NameMatch.Find(tasks, t => t.Id, task + "Task")
            ?? throw new McpException($"No task '{task}'. Tasks: {string.Join(", ", tasks.Select(t => t.Id))}.");
        if (match.ScheduledTasks.Any(s => s.Running))
            throw new McpException($"{match.Id} is already running. system_status shows when it finishes.");

        // Run it the way its schedule does; tasks without arguments reject any.
        var args = match.ScheduledTasks.Select(s => s.Args).FirstOrDefault(a => a is not null);
        await tunarr.RunTaskAsync(match.Id, args?.DeepClone(), cancellationToken).ConfigureAwait(false);

        return new RunTaskResult(match.Id, match.Description,
            $"Started {match.Id} in Tunarr's background. system_status shows it running, then its new last run time.");
    }
}
