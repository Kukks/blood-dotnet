using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Blood.Runtime;

namespace Blood.Dotnet;

internal static class Program
{
    private const string FrontendFlag = "--internal-dotnet-frontend";

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
            {
                PrintHelp();
                return 0;
            }

            if (args[0] is "-v" or "--version")
            {
                Console.WriteLine($"blood-dotnet {typeof(Program).Assembly.GetName().Version!.ToString(3)}");
                return 0;
            }

            return args[0] switch
            {
                "build" => Build(args[1..], run: false),
                "run" => Build(args[1..], run: true),
                "selftest" => SelfTest.Run(args[1..]),
                _ => UnknownVerb(args[0]),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            if (Environment.GetEnvironmentVariable("BLOOD_DOTNET_TRACE") == "1")
            {
                Console.Error.WriteLine(ex);
            }
            return 1;
        }
    }

    private static int UnknownVerb(string verb)
    {
        Console.Error.WriteLine($"error: unknown command `{verb}`");
        Console.Error.WriteLine("run `blood-dotnet --help` for usage");
        return 2;
    }

    internal static int Build(string[] args, bool run)
    {
        var usage = run
            ? "usage: blood-dotnet run <FILE.blood|DIR> [--blood PATH] [--entry NAME] [--bind NAME=TYPE.METHOD]... [--reference PATH]... [-- ARGS...]"
            : "usage: blood-dotnet build <FILE.blood|DIR> [-o OUT.dll] [--blood PATH] [--entry NAME] [--bind NAME=TYPE.METHOD]... [--reference PATH]...";
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine(usage);
            return 0;
        }

        string? input = null;
        string? output = null;
        string? blood = null;
        string? entry = null;
        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
        var references = new List<string>();
        var childArgs = new List<string>();
        var passthrough = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (passthrough)
            {
                childArgs.Add(arg);
                continue;
            }

            if (arg == "--")
            {
                passthrough = true;
                continue;
            }

            if (arg is "-h" or "--help")
            {
                Console.WriteLine(usage);
                return 0;
            }

            if (arg is "-o" or "--output")
            {
                output = RequireValue(args, ref i, arg);
                continue;
            }

            if (arg == "--blood")
            {
                blood = RequireValue(args, ref i, arg);
                continue;
            }

            if (arg == "--entry")
            {
                entry = RequireValue(args, ref i, arg);
                continue;
            }

            if (arg == "--bind")
            {
                var parts = RequireValue(args, ref i, arg).Split('=', 2);
                if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace) || !bindings.TryAdd(parts[0], parts[1]))
                    throw new InvalidOperationException("expected a unique --bind NAME=TYPE.METHOD");
                continue;
            }

            if (arg.StartsWith("--output=", StringComparison.Ordinal))
            {
                output = arg["--output=".Length..];
                continue;
            }

            if (arg.StartsWith("--blood=", StringComparison.Ordinal))
            {
                blood = arg["--blood=".Length..];
                continue;
            }

            if (arg.StartsWith("--entry=", StringComparison.Ordinal))
            {
                entry = arg["--entry=".Length..];
                continue;
            }

            if (arg is "-r" or "--reference")
            {
                references.Add(RequireValue(args, ref i, arg));
                continue;
            }

            if (arg.StartsWith("--reference=", StringComparison.Ordinal))
            {
                references.Add(arg["--reference=".Length..]);
                continue;
            }

            if (arg.StartsWith("-", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"unknown option `{arg}`");
            }

            if (input is not null)
            {
                throw new InvalidOperationException($"unexpected argument `{arg}`");
            }

            input = arg;
        }

        if (input is null)
        {
            throw new InvalidOperationException("missing Blood input file or directory");
        }

        return BuildChecked(ResolveBlood(blood), input, entry, output, references, bindings, run, childArgs);
    }

    private static int BuildChecked(string blood, string input, string? entry, string? output, List<string> references,
        Dictionary<string, string> bindings, bool run, List<string> childArgs)
    {
        var workspace = Directory.Exists(input);
        if (workspace && string.IsNullOrWhiteSpace(entry))
            throw new InvalidOperationException("select a workspace function with --entry NAMESPACE.FUNCTION");
        if (!workspace && !File.Exists(input))
            throw new InvalidOperationException($"cannot find Blood input `{input}`");

        var name = SanitizeAssemblyName(entry ?? Path.GetFileNameWithoutExtension(input));
        output ??= Path.Combine(
            run ? Path.Combine(Path.GetTempPath(), ".blood-dotnet", "run", name) : Environment.CurrentDirectory,
            name + ".dll");
        var path = Path.GetFullPath(output);
        name = SanitizeAssemblyName(Path.GetFileNameWithoutExtension(path));
        var temp = Directory.CreateTempSubdirectory("blood-frontend-");
        try
        {
            var file = Path.Combine(temp.FullName, "program.bir");
            var start = new ProcessStartInfo(blood)
            {
                UseShellExecute = false,
                WorkingDirectory = workspace ? Path.GetFullPath(input) : Environment.CurrentDirectory,
                ArgumentList =
                {
                    FrontendFlag,
                    entry ?? "",
                    workspace ? "-" : Path.GetFullPath(input),
                    file,
                },
            };
            using var process = Process.Start(start) ?? throw new InvalidOperationException("failed to start Blood frontend");
            process.WaitForExit();
            if (process.ExitCode != 0) return process.ExitCode;
            var bir = new BirModule(File.ReadAllBytes(file));
            var result = BirCompiler.Compile(
                bir,
                new ManagedCompileOptions(name, path, references.Select(Path.GetFullPath).ToList()),
                entry,
                bindings);
            CopyRuntimeAssets(path, references);
            Console.WriteLine($"built {Path.GetFileName(path)} ({result.FunctionCount} functions from checked Blood BIR)");
            if (!run) return 0;
            if (!result.HasEntryPoint) throw new InvalidOperationException("selected function is a library entry");
            return RunDotnet(path, childArgs);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    internal static string ResolveBlood(string? explicitPath)
    {
        var candidate = explicitPath;
        if (string.IsNullOrWhiteSpace(candidate))
            candidate = Environment.GetEnvironmentVariable("BLOOD_BIN");
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            var full = Path.GetFullPath(candidate);
            if (!File.Exists(full))
                throw new InvalidOperationException($"Blood compiler not found: {full}");
            return full;
        }

        var names = OperatingSystem.IsWindows() ? new[] { "blood.exe", "blood" } : new[] { "blood" };
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(
                     Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                var path = Path.Combine(directory.Trim('"'), name);
                if (File.Exists(path))
                    return Path.GetFullPath(path);
            }
        }

        throw new InvalidOperationException(
            "cannot find the Blood compiler; put `blood` on PATH, set BLOOD_BIN, or pass --blood PATH");
    }

    private static void CopyRuntimeAssets(string outputPath, IReadOnlyList<string> references)
    {
        var outputDirectory = Path.GetDirectoryName(outputPath)
            ?? throw new InvalidOperationException("output path has no directory");
        Directory.CreateDirectory(outputDirectory);

        var runtimePath = typeof(Helpers).Assembly.Location;
        var runtimeTarget = Path.Combine(outputDirectory, "Blood.Runtime.dll");
        if (!string.Equals(Path.GetFullPath(runtimePath), Path.GetFullPath(runtimeTarget), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(runtimePath, runtimeTarget, overwrite: true);
        }

        foreach (var reference in references)
        {
            var source = Path.GetFullPath(reference);
            var destination = Path.Combine(outputDirectory, Path.GetFileName(source));
            if (!string.Equals(source, Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(source, destination, overwrite: true);
            }
        }

        var runtimeConfig = new
        {
            runtimeOptions = new
            {
                tfm = "net10.0",
                framework = new
                {
                    name = "Microsoft.NETCore.App",
                    version = "10.0.0",
                },
                configProperties = new Dictionary<string, bool>
                {
                    ["System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization"] = false,
                },
            },
        };
        var runtimeConfigPath = Path.Combine(
            outputDirectory,
            Path.GetFileNameWithoutExtension(outputPath) + ".runtimeconfig.json");
        File.WriteAllText(
            runtimeConfigPath,
            JsonSerializer.Serialize(runtimeConfig, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    internal static int RunDotnet(string assemblyPath, IReadOnlyList<string> childArgs)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(assemblyPath);
        foreach (var arg in childArgs)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("failed to start `dotnet`");
        process.WaitForExit();
        return process.ExitCode;
    }

    private static string RequireValue(string[] args, ref int index, string option)
    {
        if (index + 1 >= args.Length)
        {
            throw new InvalidOperationException($"option `{option}` requires a value");
        }

        return args[++index];
    }

    private static string SanitizeAssemblyName(string value)
    {
        var builder = new StringBuilder();
        foreach (var ch in value)
        {
            builder.Append(char.IsLetterOrDigit(ch) || ch is '_' or '.' ? ch : '_');
        }

        var name = builder.ToString().Trim('.');
        if (name.Length == 0)
        {
            return "blood_app";
        }

        return char.IsDigit(name[0]) ? "_" + name : name;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            blood-dotnet - compile Blood directly to a .NET DLL (CIL)

            usage:
              blood-dotnet build <FILE.blood|DIR> [-o OUT.dll] [--blood PATH] [--entry NAME] [--bind NAME=TYPE.METHOD]... [--reference PATH]...
              blood-dotnet run <FILE.blood|DIR> [--blood PATH] [--entry NAME] [--bind NAME=TYPE.METHOD]... [--reference PATH]... [-- ARGS...]
              blood-dotnet selftest [--blood PATH]

            options:
              -o, --output PATH       output .NET assembly path (build)
              --blood PATH            native Blood compiler (default: BLOOD_BIN or `blood` on PATH)
              --entry NAME            qualified Blood function in a workspace or file
              --bind NAME=TYPE.METHOD pass a managed method to a function parameter
              -r, --reference PATH    load a .NET assembly for Blood interop (repeatable)
              -h, --help              show help
              -v, --version           show version

            Every build runs Blood's native checker, derives, ownership checks and BIR link before
            emitting a managed assembly. No C ABI or C# translation is involved.
            """);
    }
}
