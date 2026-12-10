using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

internal sealed partial class PortableStorage
{
    internal const int TrainingCompletionLimit = 100;

    // Manifest v13 adds optional per-user trainingCompletions: training the operator records by completion date
    // (DTA Training) instead of by evidence file. Each entry is an id, the kind, a real YYYY-MM-DD completion day
    // from 2000 on, and who recorded it when.
    internal static void ValidateUserTrainingCompletions(Dictionary<string, object> user)
    {
        if (!user.ContainsKey("trainingCompletions"))
            return;
        object[] completions = user["trainingCompletions"] as object[];
        if (completions == null || completions.Length > TrainingCompletionLimit)
            throw new InvalidDataException("A user has an invalid trainingCompletions list.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (object raw in completions)
        {
            Dictionary<string, object> entry = raw as Dictionary<string, object>;
            DateTime parsed;
            if (
                entry == null
                || entry.Count != 5
                || !TrainingCompletionText(entry, "id", 100)
                || !ids.Add((string)entry["id"])
                || !entry.ContainsKey("kind")
                || !"DTA Training".Equals(entry["kind"] as string, StringComparison.Ordinal)
                || !entry.ContainsKey("completedOn")
                || !(entry["completedOn"] is string)
                || !DateTime.TryParseExact(
                    (string)entry["completedOn"],
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out parsed
                )
                || parsed.Year < 2000
                || !TrainingCompletionText(entry, "recordedAt", 50)
                || !TrainingCompletionText(entry, "recordedBy", 500)
            )
                throw new InvalidDataException("A user has an invalid trainingCompletions entry.");
        }
    }

    private static bool TrainingCompletionText(Dictionary<string, object> entry, string key, int limit)
    {
        string value = entry.ContainsKey(key) ? entry[key] as string : null;
        return value != null
            && value.Trim().Length > 0
            && value.Length <= limit
            && value.IndexOfAny(new[] { '\r', '\n', '\0' }) < 0;
    }
}
