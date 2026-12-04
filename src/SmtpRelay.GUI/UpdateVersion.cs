using System;

namespace SmtpRelay.GUI
{
    // Version parsing and comparison for the update check.
    //
    // Deliberately free of any WinForms dependency so it can be compiled and
    // tested on its own. The comparison is easy to get subtly wrong (a v
    // prefix, a missing fourth part, or 1.10 sorting below 1.9 under a string
    // compare), and getting it wrong means either nagging people who are
    // already current or never telling anyone an update exists.
    internal static class UpdateVersion
    {
        /// <summary>
        /// Parses a release tag or assembly version into a four-part Version.
        /// Accepts "v1.5.8", "1.5.8", "1.5.8.0" and "v1.5.8-beta".
        /// Missing parts become 0, so "1.5.8" and "1.5.8.0" compare equal
        /// rather than the shorter one losing on an unset revision of -1.
        /// </summary>
        public static bool TryParse(string? text, out Version version)
        {
            version = new Version(0, 0, 0, 0);
            if (string.IsNullOrWhiteSpace(text)) return false;

            var s = text.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                s = s.Substring(1);

            // Keep the leading numeric part and drop any suffix such as -beta.
            var end = 0;
            while (end < s.Length && (char.IsDigit(s[end]) || s[end] == '.')) end++;
            s = s.Substring(0, end).Trim('.');

            if (s.Length == 0 || !Version.TryParse(s, out var parsed)) return false;

            version = new Version(parsed.Major,
                                  parsed.Minor,
                                  Math.Max(parsed.Build, 0),
                                  Math.Max(parsed.Revision, 0));
            return true;
        }

        /// <summary>
        /// True when <paramref name="latestTag"/> describes a release newer than
        /// <paramref name="currentVersion"/>. Returns false when either side
        /// cannot be parsed, so an unreadable tag never produces a false alarm.
        /// </summary>
        public static bool IsNewer(string? latestTag, string? currentVersion, out Version latest)
        {
            latest = new Version(0, 0, 0, 0);
            if (!TryParse(latestTag, out latest)) return false;
            if (!TryParse(currentVersion, out var current)) return false;
            return latest > current;
        }
    }
}
