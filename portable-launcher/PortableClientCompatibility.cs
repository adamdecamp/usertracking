using System;
using System.Globalization;
using System.IO;

internal sealed partial class PortableStorage
{
    internal const string CurrentApplicationVersion = "1.9.23";

    // The first release after 1.9.7, the last release that predates manifest v14. A records file that holds an In
    // Progress user must require at least this version. app/version.ts holds the same value.
    internal const string MinimumApplicationVersionForAccountStatus = "1.9.8";

    internal static bool ValidApplicationVersion(string value)
    {
        Version parsed;
        return Version.TryParse(value, out parsed) && parsed.Major >= 0 && parsed.Minor >= 0 && parsed.Build >= 0;
    }

    internal static int CompareApplicationVersions(string left, string right)
    {
        Version first,
            second;
        if (!Version.TryParse(left, out first) || !Version.TryParse(right, out second))
            throw new InvalidDataException("The records file's client-version policy is invalid.");
        return first.CompareTo(second);
    }
}
