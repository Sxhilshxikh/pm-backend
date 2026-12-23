using System.Text.Json.Nodes;
using Projects.Api.Domain;

namespace Projects.Api.Workspaces.Validation;

internal static partial class WorkflowRules
{
    private static void NormalizeTime(
        JsonObject input,
        JsonObject row,
        JsonObject? previous,
        JsonObject project,
        IReadOnlyDictionary<string, List<JsonObject>> workspace,
        ProjectUser actor)
    {
        Owner(input, row, "Team member");
        var status = Choice(input, "status", "Status", "Draft", "Submitted", "Approved", "Returned");
        var billable = Choice(input, "billable", "Billable", "No", "Yes");
        var hours = Number(input, "hours", "Hours", 0, 24);
        if (hours == 0) throw Invalid("Enter more than zero hours.");
        if (billable == "Yes" && String(project, "type") != "Client")
            throw Conflict("Only client project time can be marked billable.");

        row["status"] = status;
        row["billable"] = billable;
        row["hours"] = hours;

        var prior = String(previous, "status");
        var valid = prior == status || (prior, status) is
            ("", "Draft" or "Submitted") or
            ("Draft", "Submitted") or
            ("Submitted", "Approved" or "Returned") or
            ("Returned", "Draft" or "Submitted");
        if (!valid) throw Conflict("Submit the time entry before it can be reviewed or approved.");

        var inBilling = previous is not null && Records(workspace, "billing")
            .Any(item => String(item, "timeId") == String(previous, "id"));
        if (previous is not null && (inBilling || prior is "Submitted" or "Approved") &&
            AnyChanged(row, previous, "name", "projectId", "owner", "ownerUserId", "date", "hours", "billable"))
            throw Conflict("Keep the details of a submitted or approved time entry unchanged.");
        if (inBilling && status != prior)
            throw Conflict("This time entry is already linked to billing.");

        if (prior == "Submitted" && status is ("Approved" or "Returned"))
        {
            if (!WorkspaceAccess.CanApprove(actor.Role, "time"))
                throw Forbidden("Only a project lead, project manager, or administrator can review submitted time.");
            var ownerId = String(previous, "ownerUserId");
            var owner = String(previous, "owner");
            if (!(actor.Id == ProjectUser.Local.Id && actor.Role == WorkspaceAccess.Administrator) &&
                (ownerId == actor.Id || String(previous, "createdByUserId") == actor.Id ||
                (ownerId.Length == 0 &&
                 (owner.Equals(actor.Email, StringComparison.OrdinalIgnoreCase) ||
                  owner.Equals(actor.Name, StringComparison.OrdinalIgnoreCase)))))
                throw Forbidden("You cannot review your own time entry.");
            if (status == "Returned" && String(row, "notes").Length == 0)
                throw Invalid("Enter the reason for returning the time entry.");
        }
    }

    private static void NormalizeBilling(
        JsonObject input,
        JsonObject row,
        JsonObject? previous,
        JsonObject project,
        IReadOnlyDictionary<string, List<JsonObject>> workspace)
    {
        if (String(project, "type") != "Client")
            throw Conflict("Billing is available for client projects.");
        var status = Choice(input, "status", "Status", "Draft", "Ready to invoice", "Invoiced");
        var timeId = Text(input, "timeId", "Approved billable entry", 100);
        var projectId = String(row, "projectId");
        var entry = Find(workspace, "time", timeId);
        if (entry is null || String(entry, "projectId") != projectId ||
            String(entry, "billable") != "Yes" || String(entry, "status") != "Approved")
            throw Conflict("Choose an approved billable time entry for this client project.");
        var priorId = String(previous, "id");
        if (Records(workspace, "billing").Any(item => String(item, "id") != priorId && String(item, "timeId") == timeId))
            throw Conflict("This approved time entry already has a billing item.");

        var prior = String(previous, "status");
        var valid = prior == status || (prior, status) is
            ("", "Draft") or ("Draft", "Ready to invoice") or ("Ready to invoice", "Draft" or "Invoiced");
        if (!valid) throw Conflict("Create a draft and mark it Ready to invoice before marking it Invoiced.");

        var rate = Money(input, "rate", "Hourly rate");
        var hours = Number(entry, "hours", "Approved hours", 0, 24);
        row["status"] = status;
        row["timeId"] = timeId;
        row["rate"] = rate;
        row["hours"] = hours;
        row["amount"] = decimal.Round(hours * rate, 2, MidpointRounding.AwayFromZero);

        if (previous is not null && prior != "Draft" &&
            AnyChanged(row, previous, "projectId", "timeId", "rate", "date"))
            throw Conflict("Return this item to Draft before editing billing details. Invoiced details are read-only.");
    }

    private static void NormalizeClosure(
        JsonObject input,
        JsonObject row,
        JsonObject? previous,
        JsonObject project,
        IReadOnlyDictionary<string, List<JsonObject>> workspace,
        ProjectUser actor)
    {
        var status = Choice(input, "status", "Status", "In review", "Closed");
        var projectId = String(row, "projectId");
        var priorId = String(previous, "id");
        if (previous is not null && String(previous, "projectId") != projectId)
            throw Conflict("Keep the project of a saved closure review unchanged.");
        if (Records(workspace, "close").Any(item => String(item, "id") != priorId && String(item, "projectId") == projectId))
            throw Conflict("Open the existing closure record for this project.");
        if (String(project, "status") is not ("Active" or "On hold"))
            throw Conflict("Approve and activate the project before reviewing closure.");

        row["status"] = status;
        if (status == "In review")
        {
            Owner(input, row, "Approved by");
            return;
        }

        if (!WorkspaceAccess.CanApprove(actor.Role, "close"))
            throw Forbidden("Only a project lead, project manager, or administrator can close a project.");
        if (String(row, "notes").Length == 0)
            throw Invalid("Record what was accepted and who will take over.");
        if (Records(workspace, "tasks").Any(item => String(item, "projectId") == projectId && String(item, "status") != "Done") ||
            Records(workspace, "milestones").Any(item => String(item, "projectId") == projectId && String(item, "status") != "Complete"))
            throw Conflict("Finish all open tasks and milestones before closing.");

        var billing = Records(workspace, "billing").Where(item => String(item, "projectId") == projectId).ToList();
        if (billing.Any(item => String(item, "status") != "Invoiced"))
            throw Conflict("Finish all open billing items before closing.");
        if (String(project, "type") == "Client")
        {
            var billable = Records(workspace, "time")
                .Where(item => String(item, "projectId") == projectId && String(item, "billable") == "Yes").ToList();
            if (billable.Any(entry => String(entry, "status") != "Approved"))
                throw Conflict("Resolve pending billable time entries before closing.");
            var invoiced = billing.Select(item => String(item, "timeId")).ToHashSet(StringComparer.Ordinal);
            if (billable.Any(entry => !invoiced.Contains(String(entry, "id"))))
                throw Conflict("Invoice all approved billable time before closing the client project.");
        }

        row["owner"] = actor.Name;
        row["ownerUserId"] = actor.Id;
    }

}
