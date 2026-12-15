#nullable enable

using System;
using System.Collections.Generic;
using System.IO;

namespace Dinext.Project.AddIn
{
    internal sealed class TraceScenario
    {
        private readonly HashSet<string> blockedActions;
        private readonly string? blockedValue;

        public TraceScenario(string planPath, string tracePath, string caseId, string? blockedValue,
            IEnumerable<string>? blockedActions)
        {
            PlanPath = RequirePath(planPath, ".mpp");
            TracePath = RequirePath(tracePath, ".jsonl");
            CaseId = string.IsNullOrWhiteSpace(caseId) ? throw new ArgumentException("Provide a case ID.") : caseId;
            this.blockedValue = blockedValue;
            this.blockedActions = new HashSet<string>(blockedActions ?? Array.Empty<string>(), StringComparer.Ordinal);
        }

        public string PlanPath { get; }
        public string TracePath { get; }
        public string CaseId { get; }

        public bool MatchesPlan(string? candidate)
        {
            return !string.IsNullOrEmpty(candidate) && Path.IsPathRooted(candidate) &&
                string.Equals(Path.GetFullPath(candidate), PlanPath, StringComparison.OrdinalIgnoreCase);
        }

        public bool ShouldCancel(string? candidate, string action, object? value)
        {
            if (!MatchesPlan(candidate) || !blockedActions.Contains(action))
                return false;
            return action != "Task.Name" && action != "Task.Text8" ||
                value is string proposed && string.Equals(proposed, blockedValue, StringComparison.Ordinal);
        }

        private static string RequirePath(string path, string extension)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) ||
                !string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"An absolute {extension} path is required.");
            }
            return Path.GetFullPath(path);
        }
    }
}
