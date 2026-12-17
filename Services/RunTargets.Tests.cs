using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Boo.Services;

/// <summary>
/// The project's tests: where they are and what runs them (dotnet test, pytest, vitest/jest, go test, cargo test, mvn
/// test, phpunit, rspec, flutter test, mix test, swift test…). And, when done, how many pass and fail, reading
/// the summary each tool writes.
/// </summary>
public static partial class RunTargets
{
    public static List<RunTarget> FindTests(string root)
    {
        var found = new List<RunTarget>();
        if (!Directory.Exists(root)) return found;
        int visited = 0;
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));
        while (queue.Count > 0 && visited++ < MaxFolders)
        {
            var (dir, depth) = queue.Dequeue();
            string[] files;
            try { files = Directory.GetFiles(dir); } catch { continue; }
            var names = new HashSet<string>(files.Select(Path.GetFileName)!, StringComparer.OrdinalIgnoreCase);
            try { DetectTests(root, dir, files, names, found); }
            catch (Exception ex) { BooLog.Error("find tests in " + dir, ex); }
            if (depth >= MaxDepth) continue;
            string[] subs;
            try { subs = Directory.GetDirectories(dir); } catch { continue; }
            foreach (var sub in subs.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(sub);
                if (Skip.Contains(name) || name.StartsWith('.')) continue;
                queue.Enqueue((sub, depth + 1));
            }
        }
        return found;
    }

    private static void DetectTests(string root, string dir, string[] files, HashSet<string> names, List<RunTarget> found)
    {
        var rel = Path.GetRelativePath(root, dir);
        if (rel == ".") rel = "";
        string folderName = new DirectoryInfo(dir).Name;
        void Add(string name, string lang, string fw, string cmd) =>
            found.Add(new RunTarget($"test:{rel}:{name}", name, lang, fw, dir, rel, cmd));
        bool HasDir(string d) => Directory.Exists(Path.Combine(dir, d));

        // ── .NET: the test projects ──
        foreach (var proj in files.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
                                              || f.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase)))
        {
            var xml = Read(proj);
            if (!Regex.IsMatch(xml, @"<IsTestProject>\s*true|Microsoft\.NET\.Test\.Sdk|""xunit|""NUnit|""MSTest|TUnit", RegexOptions.IgnoreCase)) continue;
            var fw = Regex.IsMatch(xml, @"""xunit", RegexOptions.IgnoreCase) ? "xUnit" : Regex.IsMatch(xml, @"""NUnit", RegexOptions.IgnoreCase) ? "NUnit"
                   : Regex.IsMatch(xml, @"MSTest", RegexOptions.IgnoreCase) ? "MSTest" : Regex.IsMatch(xml, "TUnit") ? "TUnit" : "dotnet test";
            var lang = proj.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) ? "F#" : proj.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase) ? "Visual Basic" : "C#";
            // In English: that way the summary («total: 3; failed: 1…») comes out the same on any Windows.
            Add(Path.GetFileNameWithoutExtension(proj), lang, fw, $"$env:DOTNET_CLI_UI_LANGUAGE='en'; dotnet test '{Ps(proj)}'");
        }

        // ── Node: the «test» script (if it isn't npm init's placeholder) ──
        if (names.Contains("package.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(Read(Path.Combine(dir, "package.json")), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                var r = doc.RootElement;
                var test = r.TryGetProperty("scripts", out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty("test", out var t) ? t.GetString() : null;
                var deps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var key in new[] { "dependencies", "devDependencies" })
                    if (r.TryGetProperty(key, out var d) && d.ValueKind == JsonValueKind.Object) foreach (var p in d.EnumerateObject()) deps.Add(p.Name);
                var pm = PackageManager(root, dir);
                var name = r.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } nn ? nn : folderName;
                var lang = names.Contains("tsconfig.json") || deps.Contains("typescript") ? "TypeScript" : "JavaScript";
                string fw = deps.Contains("vitest") ? "Vitest" : deps.Contains("jest") ? "Jest" : deps.Contains("mocha") ? "Mocha"
                          : deps.Contains("@playwright/test") ? "Playwright" : deps.Contains("karma") ? "Karma" : "npm test";
                // CI=true: Vitest and Jest run once and finish (without staying to watch for changes).
                if (test is { Length: > 0 } && !test.Contains("no test specified"))
                    Add(name, lang, fw, $"$env:CI='true'; {(pm == "npm" ? "npm test" : $"{pm} test")}");
                else if (deps.Contains("vitest")) Add(name, lang, fw, "$env:CI='true'; npx vitest run");
                else if (deps.Contains("jest")) Add(name, lang, fw, "$env:CI='true'; npx jest");
            }
            catch (JsonException) { }
        }
        else if (names.Contains("deno.json") || names.Contains("deno.jsonc"))
        {
            if (files.Any(f => Regex.IsMatch(Path.GetFileName(f), @"[._]test\.(ts|js)$"))) Add(folderName, "TypeScript", "Deno", "deno test -A");
        }

        // ── Python: pytest (or unittest if it doesn't use it) ──
        bool pyProject = names.Contains("pyproject.toml") || names.Contains("requirements.txt") || names.Contains("setup.py") || names.Contains("Pipfile")
                         || names.Contains("pytest.ini") || names.Contains("tox.ini");
        if (pyProject)
        {
            var deps = string.Join("\n", new[] { "pyproject.toml", "requirements.txt", "requirements-dev.txt", "Pipfile", "setup.cfg", "tox.ini", "pytest.ini" }
                .Where(names.Contains).Select(f => Read(Path.Combine(dir, f))));
            bool tests = HasDir("tests") || HasDir("test") || files.Any(f => Regex.IsMatch(Path.GetFileName(f), @"^test_.*\.py$|_test\.py$"));
            var py = PythonExe(root, dir);
            if (deps.Contains("pytest", StringComparison.OrdinalIgnoreCase) || names.Contains("pytest.ini") || names.Contains("conftest.py"))
                Add(folderName, "Python", "pytest", $"{py} -m pytest");
            else if (tests)
                Add(folderName, "Python", "unittest", $"{py} -m unittest discover -s {(HasDir("tests") ? "tests" : HasDir("test") ? "test" : ".")}");
        }

        // ── Go, Rust ──
        if (names.Contains("go.mod"))
        {
            bool any;
            try { any = Directory.EnumerateFiles(dir, "*_test.go", SearchOption.AllDirectories).Any(); } catch { any = false; }
            if (any) Add(folderName, "Go", "go test", "go test ./...");
        }
        if (names.Contains("Cargo.toml")) Add(CargoName(dir) ?? folderName, "Rust", "cargo test", "cargo test");

        // ── Java / Kotlin ──
        if (names.Contains("pom.xml") && HasDir(Path.Combine("src", "test")))
            Add(folderName, "Java", "Maven", $"{(names.Contains("mvnw.cmd") ? @".\mvnw.cmd" : "mvn")} test");
        else if ((names.Contains("build.gradle") || names.Contains("build.gradle.kts")) && HasDir(Path.Combine("src", "test")))
            Add(folderName, names.Contains("build.gradle.kts") ? "Kotlin" : "Java", "Gradle", $"{(names.Contains("gradlew.bat") ? @".\gradlew.bat" : "gradle")} test");

        // ── PHP, Ruby, Dart, Elixir, Swift ──
        if (names.Contains("phpunit.xml") || names.Contains("phpunit.xml.dist"))
            Add(folderName, "PHP", "PHPUnit", names.Contains("artisan") ? "php artisan test" : @"php vendor\bin\phpunit");
        if (names.Contains("Gemfile"))
        {
            if (HasDir("spec")) Add(folderName, "Ruby", "RSpec", "bundle exec rspec");
            else if (HasDir("test") && File.Exists(Path.Combine(dir, "bin", "rails"))) Add(folderName, "Ruby", "Rails", "ruby bin/rails test");
        }
        if (names.Contains("pubspec.yaml") && HasDir("test"))
        {
            bool flutter = Read(Path.Combine(dir, "pubspec.yaml")).Contains("flutter:", StringComparison.OrdinalIgnoreCase);
            Add(folderName, "Dart", flutter ? "Flutter" : "Dart", flutter ? "flutter test" : "dart test");
        }
        if (names.Contains("mix.exs") && HasDir("test")) Add(folderName, "Elixir", "ExUnit", "mix test");
        if (names.Contains("Package.swift") && HasDir("Tests")) Add(folderName, "Swift", "XCTest", "swift test");
    }

    // ───────────── The summary at the end ─────────────

    /// <summary>How many tests pass, fail and are skipped (null if the tool doesn't say it with numbers).</summary>
    public sealed record TestSummary(int Passed, int Failed, int Skipped)
    {
        public int Total => Passed + Failed + Skipped;
        /// <summary>What is counted: tests (or packages, with go test).</summary>
        public bool Packages { get; init; }
    }

    public static TestSummary? Summarize(string output)
    {
        int Num(Match m, string group) => m.Groups[group].Success && int.TryParse(m.Groups[group].Value, out var n) ? n : 0;
        int Word(string text, string word) => Regex.Match(text, $@"(\d+)\s+{word}") is { Success: true } m ? int.Parse(m.Groups[1].Value) : 0;

        // dotnet test (.NET 9 onwards): «Test summary: total: 12, failed: 1, succeeded: 11, skipped: 0»
        var all = Regex.Matches(output, @"total:\s*(?<t>\d+)[,;]\s*(failed|con errores):\s*(?<f>\d+)[,;]\s*(succeeded|correcto):\s*(?<p>\d+)[,;]\s*(skipped|omitido):\s*(?<s>\d+)", RegexOptions.IgnoreCase);
        if (all.Count > 0) return new(all.Sum(m => Num(m, "p")), all.Sum(m => Num(m, "f")), all.Sum(m => Num(m, "s")));
        // dotnet test (earlier): «Failed!  - Failed: 1, Passed: 11, Skipped: 0, Total: 12» (one per project)
        all = Regex.Matches(output, @"Failed:\s*(?<f>\d+),\s*Passed:\s*(?<p>\d+),\s*Skipped:\s*(?<s>\d+)");
        if (all.Count > 0) return new(all.Sum(m => Num(m, "p")), all.Sum(m => Num(m, "f")), all.Sum(m => Num(m, "s")));
        // cargo: «test result: ok. 5 passed; 0 failed; 1 ignored» (one per crate or binary)
        all = Regex.Matches(output, @"test result: \w+\. (?<p>\d+) passed; (?<f>\d+) failed; (?<s>\d+) ignored");
        if (all.Count > 0) return new(all.Sum(m => Num(m, "p")), all.Sum(m => Num(m, "f")), all.Sum(m => Num(m, "s")));
        // Maven: «Tests run: 12, Failures: 1, Errors: 0, Skipped: 0» (the last one is the total)
        all = Regex.Matches(output, @"Tests run:\s*(?<t>\d+),\s*Failures:\s*(?<f>\d+),\s*Errors:\s*(?<e>\d+),\s*Skipped:\s*(?<s>\d+)");
        if (all.Count > 0)
        {
            var m = all[^1];
            int failed = Num(m, "f") + Num(m, "e");
            return new(Num(m, "t") - failed - Num(m, "s"), failed, Num(m, "s"));
        }
        // pytest: «==== 10 passed, 1 failed, 2 skipped in 0.31s ====»
        if (Regex.Matches(output, @"=+ (?<r>[^=\n]*\d+ (passed|failed|error|errors|skipped)[^=\n]*) in [\d.]+s") is { Count: > 0 } py)
        {
            var r = py[^1].Groups["r"].Value;
            return new(Word(r, "passed"), Word(r, "failed") + Word(r, "errors?"), Word(r, "skipped"));
        }
        // Jest / artisan test: «Tests:       1 failed, 11 passed, 12 total»
        if (Regex.Matches(output, @"Tests:\s+(?<r>[^\n]*\d+ (passed|failed)[^\n]*)") is { Count: > 0 } jest)
        {
            var r = jest[^1].Groups["r"].Value;
            return new(Word(r, "passed"), Word(r, "failed"), Word(r, "skipped") + Word(r, "todo"));
        }
        // Vitest: «Tests  11 passed | 1 failed (12)»
        if (Regex.Matches(output, @"Tests\s+(?<r>[^\n(]*\d+ (passed|failed)[^\n(]*)\(\d+\)") is { Count: > 0 } vitest)
        {
            var r = vitest[^1].Groups["r"].Value;
            return new(Word(r, "passed"), Word(r, "failed"), Word(r, "skipped"));
        }
        // RSpec: «12 examples, 1 failure, 2 pending» · ExUnit: «12 tests, 1 failure»
        if (Regex.Matches(output, @"(?<t>\d+) (examples?|tests?), (?<f>\d+) failures?(, (?<s>\d+) (pending|skipped|excluded))?") is { Count: > 0 } rs)
        {
            var m = rs[^1];
            return new(Num(m, "t") - Num(m, "f") - Num(m, "s"), Num(m, "f"), Num(m, "s"));
        }
        // PHPUnit: «OK (12 tests, 30 assertions)» or «Tests: 12, Assertions: 30, Failures: 1.»
        if (Regex.Match(output, @"OK \((?<t>\d+) tests?") is { Success: true } ok) return new(Num(ok, "t"), 0, 0);
        if (Regex.Matches(output, @"Tests: (?<t>\d+), Assertions: \d+(, Errors: (?<e>\d+))?(, Failures: (?<f>\d+))?(, Skipped: (?<s>\d+))?") is { Count: > 0 } pu)
        {
            var m = pu[^1];
            int failed = Num(m, "f") + Num(m, "e");
            return new(Num(m, "t") - failed - Num(m, "s"), failed, Num(m, "s"));
        }
        // Dart / Flutter: «00:02 +12 ~1 -1: Some tests failed.» / «+12: All tests passed!»
        if (Regex.Matches(output, @"\+(?<p>\d+)( ~(?<s>\d+))?( -(?<f>\d+))?: (All tests passed|Some tests failed)") is { Count: > 0 } dart)
        {
            var m = dart[^1];
            return new(Num(m, "p"), Num(m, "f"), Num(m, "s"));
        }
        // Swift: «Executed 12 tests, with 1 failure»
        if (Regex.Matches(output, @"Executed (?<t>\d+) tests?, with (?<f>\d+) failures?") is { Count: > 0 } sw)
        {
            var m = sw[^1];
            return new(Num(m, "t") - Num(m, "f"), Num(m, "f"), 0);
        }
        // unittest: «Ran 3 tests in 0.001s» and then «OK», «OK (skipped=1)» or «FAILED (failures=1, errors=1)»
        if (Regex.Matches(output, @"Ran (?<t>\d+) tests? in [\d.]+s\s*(?<r>OK|FAILED)(\s*\((?<d>[^)]*)\))?") is { Count: > 0 } ut)
        {
            var m = ut[^1];
            var d = m.Groups["d"].Value;
            int Part(string name) => Regex.Match(d, name + @"=(\d+)") is { Success: true } x ? int.Parse(x.Groups[1].Value) : 0;
            int failed = Part("failures") + Part("errors"), skipped = Part("skipped") + Part("expected failures");
            return new(Num(m, "t") - failed - skipped, failed, skipped);
        }
        // go test: one line per package («ok  example/x 0.2s» or «FAIL example/y»): packages are counted
        int goOk = Regex.Matches(output, @"(?m)^ok\s+\S+").Count, goFail = Regex.Matches(output, @"(?m)^FAIL\s+\S+").Count;
        if (goOk + goFail > 0) return new(goOk, goFail, 0) { Packages = true };
        return null;
    }
}
