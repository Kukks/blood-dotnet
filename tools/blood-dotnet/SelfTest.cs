using System.Diagnostics;

namespace Blood.Dotnet;

internal static class SelfTest
{
    public static int Run(string[] args)
    {
        string? blood = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--blood" or "--frontend" && i + 1 < args.Length)
            {
                blood = args[++i];
                continue;
            }

            Console.Error.WriteLine("usage: blood-dotnet selftest [--blood PATH]");
            return 2;
        }

        var frontend = Program.ResolveBlood(blood);
        var root = Path.Combine(Path.GetTempPath(), "blood-dotnet-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var passed = 0;
        var failed = 0;
        try
        {
            var assembly = typeof(SelfTest).Assembly;
            string Source(string name)
            {
                var target = Path.Combine(root, name);
                using var stream = assembly.GetManifestResourceStream("tests/checked/" + name)!;
                using var file = File.Create(target);
                stream.CopyTo(file);
                return target;
            }

            foreach (var example in new[] { "derive", "flow", "defer", "bytes" })
            {
                RunCase($"checked/{example}", () => RunBlood(
                    Source(example + ".blood"), frontend, [], Path.Combine(root, example + ".dll")));
            }

            var input = Source("interop.blood");
            RunCase("checked/interop", () => RunBlood(
                input, frontend,
                ["--entry", "checked_interop.execute",
                    "--bind", "absolute=System.Math.Abs", "--bind", "print_number=System.Console.WriteLine"],
                Path.Combine(root, "interop.dll")));
            RunCase("checked/library", () =>
            {
                var output = Path.Combine(root, "add.dll");
                var code = Program.Build([input, "--blood", frontend,
                    "--entry", "checked_interop.add", "-o", output], run: false);
                if (code != 0) return code;
                var lib = System.Reflection.Assembly.Load(File.ReadAllBytes(output));
                var add = lib.GetType("Blood.Generated.Program")!.GetMethod("add")!;
                return lib.EntryPoint == null && add.Invoke(null, [22, 20]) is 42 ? 0 : 1;
            });
            RunCase("checked/ownership", () =>
            {
                var output = Path.Combine(root, "invalid.dll");
                var result = RunProcess("dotnet", [assembly.Location, "build", Source("ownership.blood"),
                    "--blood", frontend, "-o", output], Environment.CurrentDirectory);
                if (result.ExitCode != 0 && result.StdErr.Contains("use_after_move", StringComparison.Ordinal)
                    && !File.Exists(output))
                    return 0;
                Console.Error.WriteLine(result.StdErr);
                return 1;
            });

            Console.WriteLine($"selftest: {passed} passed, {failed} failed");
            return failed == 0 ? 0 : 1;
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        int RunBlood(string source, string compiler, IReadOnlyList<string> extra, string output)
        {
            var arguments = new List<string> { source, "--blood", compiler, "-o", output };
            arguments.AddRange(extra);
            var code = Program.Build([.. arguments], run: false);
            if (code != 0) return code;
            using var image = Mono.Cecil.AssemblyDefinition.ReadAssembly(output);
            if (image.EntryPoint.Body is { HasVariables: true, InitLocals: false })
                throw new InvalidOperationException("entry point has uninitialized locals");
            return Program.RunDotnet(output, []);
        }

        void RunCase(string label, Func<int> action)
        {
            try
            {
                var code = action();
                if (code == 0)
                {
                    passed++;
                    Console.WriteLine($"PASS {label}");
                }
                else
                {
                    failed++;
                    Console.WriteLine($"FAIL {label} (exit {code})");
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"FAIL {label}: {ex.Message}");
            }
        }
    }

    private static (int ExitCode, string StdOut, string StdErr) RunProcess(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory)
    {
        var info = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException($"failed to start `{fileName}`");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }
}
