using Aiursoft.Canon.BackgroundJobs;
using Aiursoft.LicenseServer.Services.Support;

namespace Aiursoft.LicenseServer.Services.BackgroundJobs;

/// <summary>
/// Periodically checks open customer support tickets waiting for support attention beyond
/// the configured SLA threshold (default 8 hours) and automatically escalates their severity
/// (Standard: sev3 -> sev2, Urgent: sev2 -> sev1) in both the database and AlertCenter.
/// Also retries pending AlertCenter incident creations and severity syncs.
/// </summary>
public class SupportTicketEscalationJob(
    SupportTicketService supportTicketService,
    ILogger<SupportTicketEscalationJob> logger) : IBackgroundJob
{
    public string Name => "Support Ticket SLA Escalation";

    public string Description =>
        "Checks open customer support tickets waiting unanswered past the configured SLA window (default 8 hours), " +
        "escalates Standard tickets from sev3 to sev2 and Urgent tickets from sev2 to sev1, " +
        "and retries pending AlertCenter incident synchronizations.";

    public async Task ExecuteAsync()
    {
        logger.LogInformation("SupportTicketEscalationJob started.");
        var result = await supportTicketService.ProcessEscalationsAndPendingSyncsAsync();
        logger.LogInformation(
            "SupportTicketEscalationJob finished. Escalated={Escalated}, PendingCreated={PendingCreated}, PendingSeveritySynced={PendingSeveritySynced}, SyncFailures={SyncFailures}.",
            result.EscalatedCount,
            result.PendingIncidentCreationsSucceeded,
            result.PendingSeveritySyncsSucceeded,
            result.SyncFailureCount);
    }
}
