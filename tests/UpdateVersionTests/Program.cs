using System;
using System.Collections.Generic;
using SmtpRelay.GUI;

namespace UpdateVersionTests
{
    // Checks the update check's version comparison against the cases that
    // actually bite. Most of these are drawn from real tagging in this repo:
    // releases are tagged "v1.5.7" while the assembly reports "1.5.7.0", and
    // a release once got tagged without the v at all.
    internal static class Program
    {
        private static int _failures;

        private static int Main()
        {
            // tag, installed, expect an update
            var cases = new List<(string Tag, string Installed, bool Expect, string Why)>
            {
                // The everyday case.
                ("v1.5.8", "1.5.7.0", true,  "newer patch release"),

                // Tag carries a v, assembly has four parts. These are the SAME
                // version and must not nag someone who is already current.
                ("v1.5.7", "1.5.7.0", false, "v-prefixed tag equal to installed"),
                ("1.5.7",  "1.5.7.0", false, "bare tag equal to installed"),
                ("1.5.7.0","1.5.7.0", false, "identical four-part"),

                // Never offer a downgrade.
                ("v1.5.6", "1.5.7.0", false, "older release than installed"),

                // Numeric, not lexical. "1.10.0" < "1.9.0" under a string
                // compare, which would hide every update after .9.
                ("v1.10.0", "1.9.0.0",  true,  "1.10 is newer than 1.9"),
                ("v1.9.0",  "1.10.0.0", false, "1.9 is older than 1.10"),
                ("v2.0.0",  "1.99.99.0", true, "major bump"),

                // Minor and major boundaries.
                ("v1.6.0", "1.5.99.0", true,  "minor bump"),
                ("v1.5.8", "1.5.8.1",  false, "installed revision is ahead"),

                // Suffixed tags still parse to their numeric part. The API
                // endpoint excludes pre-releases, but a tag may still be
                // decorated, and a parse failure must not crash the check.
                ("v1.5.9-beta", "1.5.8.0", true,  "suffix ignored, still newer"),
                ("v1.5.8-rc.1", "1.5.8.0", false, "suffix ignored, same version"),

                // Garbage must mean "no update", never a false alarm.
                ("",         "1.5.7.0", false, "empty tag"),
                ("latest",   "1.5.7.0", false, "non-numeric tag"),
                ("v",        "1.5.7.0", false, "v with no digits"),
                (null!,      "1.5.7.0", false, "null tag"),
                ("v1.5.8",   "",        false, "unreadable installed version"),
            };

            foreach (var c in cases)
            {
                var got = UpdateVersion.IsNewer(c.Tag, c.Installed, out var parsed);
                var ok  = got == c.Expect;
                if (!ok) _failures++;

                Console.WriteLine(
                    $"{(ok ? "pass" : "FAIL")}  tag={Show(c.Tag),-14} installed={Show(c.Installed),-11} " +
                    $"update={got,-5} expected={c.Expect,-5} ({c.Why})");

                if (!ok)
                    Console.WriteLine($"        parsed tag as {parsed}");
            }

            // Padding is the mechanism behind several cases above, so assert it
            // directly too rather than only through IsNewer.
            AssertParse("v1.5.8",  "1.5.8.0");
            AssertParse("1.5.8",   "1.5.8.0");
            AssertParse("1.5",     "1.5.0.0");
            AssertParse("1.5.8.2", "1.5.8.2");

            Console.WriteLine();
            if (_failures > 0)
            {
                Console.WriteLine($"FAIL: {_failures} case(s) wrong.");
                return 1;
            }

            Console.WriteLine($"PASS: {cases.Count} comparison cases and 4 parse cases.");
            return 0;
        }

        private static void AssertParse(string input, string expected)
        {
            var ok = UpdateVersion.TryParse(input, out var v) && v.ToString() == expected;
            if (!ok)
            {
                _failures++;
                Console.WriteLine($"FAIL  parse {input} -> {v} (expected {expected})");
            }
            else
            {
                Console.WriteLine($"pass  parse {input,-10} -> {v}");
            }
        }

        private static string Show(string? s) =>
            s is null ? "(null)" : s.Length == 0 ? "(empty)" : s;
    }
}
