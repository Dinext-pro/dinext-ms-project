using System.Globalization;
using static Dinext.Project.DesktopProbe.ProjectDispatch;

namespace Dinext.Project.DesktopProbe;

internal sealed partial class ProjectDesktop
{
    private static void VerifyApprovedExportFields(object project, string? returnReference)
    {
        if (Number(Get(project, "CustomDocumentProperties"), "Count") != 0)
            throw new InvalidDataException("The contractor file contains custom document properties.");

        var properties = Get(project, "BuiltinDocumentProperties");
        // Office document-property IDs for subject, author, keywords, comments,
        // last author, category, manager, company and hyperlink base.
        foreach (var index in new[] { 2, 3, 4, 5, 7, 18, 20, 21, 29 })
        {
            if (!IsBlank(GetNullable(Get(properties, "Item", index), "Value")))
                throw new InvalidDataException($"The contractor file contains a restricted document property ({index}).");
        }

        var currency = (string)Get(project, "CurrencySymbol");
        var summary = Get(project, "ProjectSummaryTask");
        if (returnReference is not null && !Equals(ReturnValue(project), ReturnPrefix + returnReference))
            throw new InvalidDataException("Project did not retain the return reference.");
        VerifyTask(summary, currency, returnReference is not null);
        foreach (var task in CollectionItems(Get(project, "Tasks")))
            VerifyTask(task, currency, false);

        var resources = Get(project, "Resources");
        foreach (var resource in CollectionItems(resources))
        {
            VerifyContractorRow(resource, currency);
            RequireBlank(resource, "EmailAddress", "WindowsUserAccount", "Code", "Group", "MaterialLabel");
            RequireZero(resource, currency, "StandardRate", "OvertimeRate", "CostPerUse");
            foreach (var table in CollectionItems(Get(resource, "CostRateTables")))
            foreach (var rate in CollectionItems(Get(table, "PayRates")))
                RequireZero(rate, currency, "StandardRate", "OvertimeRate", "CostPerUse");
        }

        // A new resource reads the saved default rates even for a plan with no resources.
        // This document is open read-only and will be closed without saving.
        var sample = Call(resources, "Add", "Rate check")
            ?? throw new InvalidDataException("Project could not verify the default pay rates.");
        RequireZero(sample, currency, "StandardRate", "OvertimeRate", "CostPerUse");
    }

    private static void VerifyTask(object task, string currency, bool hasReturnReference)
    {
        RequireBlank(task, "Contact");
        VerifyContractorRow(task, currency, hasReturnReference);
        RequireZero(task, currency, "FixedCost");
        foreach (var assignment in CollectionItems(Get(task, "Assignments")))
            VerifyContractorRow(assignment, currency);
    }

    private static void VerifyContractorRow(object item, string currency, bool hasReturnReference = false)
    {
        RequireBlank(item, "Notes", "Hyperlink", "HyperlinkAddress", "HyperlinkSubAddress");
        if (Get(item, "LinkedFields") is not false)
            throw new InvalidDataException("The contractor file contains links to fields outside the schedule.");
        RequireZero(item, currency, "Cost", "ActualCost", "BaselineCost");

        // Text fields are present even when every view hides them.
        for (var index = 1; index <= (hasReturnReference ? 29 : 30); index++)
            RequireBlank(item, "Text" + index.ToString(CultureInfo.InvariantCulture));
    }

    private static bool IsBlank(object? value) => value is null || value is string text && string.IsNullOrWhiteSpace(text);

    private static void RequireBlank(object item, params string[] fields)
    {
        foreach (var field in fields)
        {
            if (!IsBlank(GetNullable(item, field)))
                throw new InvalidDataException($"The contractor file contains restricted text ({field}).");
        }
    }

    private static void RequireZero(object item, string currency, params string[] fields)
    {
        foreach (var field in fields)
        {
            var value = GetNullable(item, field);
            if (value is string rate)
            {
                var amount = rate.Split('/', 2)[0].Trim();
                if (currency.Length != 0)
                    amount = amount.Replace(currency, "", StringComparison.Ordinal);
                if ((decimal.TryParse(amount, NumberStyles.Number, CultureInfo.CurrentCulture, out var result) ||
                    decimal.TryParse(amount, NumberStyles.Number, CultureInfo.InvariantCulture, out result)) && result == 0)
                    continue;
            }
            else if (value is 0 or 0L or 0f or 0d or 0m)
            {
                continue;
            }
            throw new InvalidDataException($"The contractor file contains a nonzero or unreadable cost field ({field}).");
        }
    }
}
