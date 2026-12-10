using System;

/// <summary>
/// Which lines of a R.A.P.T.O.R. message are highlighted in the Outlook draft. Only the file-name section is
/// highlighted, and within it only the heading, each "Format:" line and the rejection warning.
/// </summary>
internal sealed partial class TrackerContext
{
    static bool OutlookFilenameHeading(string line)
    {
        return String.Equals(line, "IMPORTANT - REQUIRED FILE NAME", StringComparison.Ordinal)
            || String.Equals(line, "IMPORTANT — REQUIRED FILE NAME", StringComparison.Ordinal)
            || String.Equals(line, "IMPORTANT - REQUIRED FILE NAMES", StringComparison.Ordinal)
            || String.Equals(line, "IMPORTANT — REQUIRED FILE NAMES", StringComparison.Ordinal);
    }

    /// <summary>A closing paragraph that follows the file-name section in every R.A.P.T.O.R. message.</summary>
    static bool OutlookFilenameSectionEnds(string line)
    {
        return line.StartsWith("Rename the file before returning it.", StringComparison.Ordinal)
            || line.StartsWith("If you", StringComparison.Ordinal)
            || line.StartsWith("For security", StringComparison.Ordinal)
            || line.StartsWith("Thank you", StringComparison.Ordinal);
    }
}
