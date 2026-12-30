using System.IO.Enumeration;
using System.Text;

namespace Blood.Dotnet;

internal sealed record PackageManifest(
    string Directory,
    string Name,
    string SourceRoot,
    IReadOnlyList<string> Dependencies,
    IReadOnlyList<string> TestDependencies,
    IReadOnlyList<string> UnloadedPatterns);

internal static class PackageResolver
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static List<string> ResolveSources(string input, bool includeTests, string? packageRoot)
    {
        var full = Path.GetFullPath(input);
        if (File.Exists(full))
        {
            if (Path.GetFileName(full).Equals("package.blood", StringComparison.OrdinalIgnoreCase))
            {
                full = Path.GetDirectoryName(full)
                    ?? throw new InvalidOperationException("package manifest has no directory");
            }
            else
            {
                return [full];
            }
        }

        if (!Directory.Exists(full))
        {
            throw new FileNotFoundException($"Blood input not found: {input}", input);
        }

        var manifestPath = Path.Combine(full, "package.blood");
        if (!File.Exists(manifestPath))
        {
            return ScanDirectory(full, null, includeTests);
        }

        var root = ResolvePackageRoot(full, packageRoot);
        var index = BuildIndex(root);
        var sources = new List<string>();
        var seenPackages = new HashSet<string>(PathComparer);
        var seenSources = new HashSet<string>(PathComparer);
        VisitPackage(full, root, includeTests, index, seenPackages, seenSources, sources);
        if (sources.Count == 0)
        {
            throw new InvalidOperationException($"no Blood source files found for package `{full}`");
        }

        return sources;
    }

    private static void VisitPackage(
        string packageDirectory,
        string packageRoot,
        bool includeTests,
        IReadOnlyDictionary<string, PackageManifest> index,
        HashSet<string> seenPackages,
        HashSet<string> seenSources,
        List<string> sources)
    {
        var normalizedDirectory = Path.GetFullPath(packageDirectory);
        if (!seenPackages.Add(normalizedDirectory))
        {
            return;
        }

        var manifestPath = Path.Combine(normalizedDirectory, "package.blood");
        if (!File.Exists(manifestPath))
        {
            throw new InvalidOperationException($"missing Blood package manifest: {manifestPath}");
        }

        var manifest = ParseManifest(manifestPath);
        var dependencies = includeTests
            ? manifest.Dependencies.Concat(manifest.TestDependencies)
            : manifest.Dependencies;
        foreach (var dependency in dependencies)
        {
            if (!index.TryGetValue(dependency, out var dependencyManifest))
            {
                throw new InvalidOperationException(
                    $"Blood package `{manifest.Name}` depends on `{dependency}`, "
                    + $"but no matching package was found under `{packageRoot}`");
            }

            VisitPackage(
                dependencyManifest.Directory,
                packageRoot,
                includeTests,
                index,
                seenPackages,
                seenSources,
                sources);
        }

        foreach (var source in ScanDirectory(manifest.Directory, manifest, includeTests, packageRoot))
        {
            if (seenSources.Add(source))
            {
                sources.Add(source);
            }
        }
    }

    private static List<string> ScanDirectory(
        string directory,
        PackageManifest? manifest,
        bool includeTests,
        string? packageRoot = null)
    {
        var sourceRoot = directory;
        if (manifest is not null)
        {
            sourceRoot = Path.GetFullPath(Path.Combine(directory, manifest.SourceRoot));
            if (!IsWithin(sourceRoot, directory))
            {
                throw new InvalidOperationException(
                    $"package `{manifest.Name}` source root `{manifest.SourceRoot}` escapes `{directory}`");
            }
        }

        if (!Directory.Exists(sourceRoot))
        {
            throw new InvalidOperationException($"Blood source directory not found: {sourceRoot}");
        }

        var sources = new List<string>();
        foreach (var path in SourceFiles(sourceRoot, manifest?.Directory).Order(StringComparer.Ordinal))
        {
            var fileName = Path.GetFileName(path);
            if (fileName.Equals("package.blood", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("workspace.blood", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!includeTests && fileName.EndsWith("_tests.blood", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (manifest is not null && IsUnloaded(manifest, path, packageRoot))
            {
                continue;
            }

            sources.Add(path);
        }

        return sources;
    }

    private static IEnumerable<string> SourceFiles(string root, string? packageDirectory)
    {
        var directories = new Stack<string>();
        directories.Push(root);
        while (directories.TryPop(out var directory))
        {
            if (packageDirectory is not null
                && !PathComparer.Equals(Path.TrimEndingDirectorySeparator(directory), Path.TrimEndingDirectorySeparator(packageDirectory))
                && File.Exists(Path.Combine(directory, "package.blood")))
            {
                continue;
            }
            foreach (var path in Directory.EnumerateFiles(directory, "*.blood"))
            {
                yield return path;
            }
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if (Path.GetFileName(child) is not ("target" or "bin" or "obj" or ".git" or ".blood-dotnet")
                    && !File.GetAttributes(child).HasFlag(FileAttributes.ReparsePoint))
                {
                    directories.Push(child);
                }
            }
        }
    }

    private static bool IsUnloaded(PackageManifest manifest, string path, string? packageRoot)
    {
        if (manifest.UnloadedPatterns.Count == 0)
        {
            return false;
        }

        var ignoreCase = OperatingSystem.IsWindows();
        var packageRelative = Path.GetRelativePath(manifest.Directory, path).Replace('\\', '/');
        var rootParent = packageRoot is null ? null : Path.GetDirectoryName(packageRoot);
        var repositoryRelative = rootParent is null
            ? ""
            : Path.GetRelativePath(rootParent, path).Replace('\\', '/');
        foreach (var rawPattern in manifest.UnloadedPatterns)
        {
            var pattern = rawPattern.Replace('\\', '/');
            if (FileSystemName.MatchesSimpleExpression(pattern, packageRelative, ignoreCase)
                || (repositoryRelative.Length > 0
                    && FileSystemName.MatchesSimpleExpression(pattern, repositoryRelative, ignoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static string ResolvePackageRoot(string packageDirectory, string? explicitRoot)
    {
        if (explicitRoot is not null)
        {
            var full = Path.GetFullPath(explicitRoot);
            if (!Directory.Exists(full))
            {
                throw new DirectoryNotFoundException($"Blood package root not found: {explicitRoot}");
            }

            return full;
        }

        var current = new DirectoryInfo(packageDirectory);
        while (current is not null)
        {
            if (current.Name.Equals("pkg", StringComparison.OrdinalIgnoreCase)
                && Directory.EnumerateFiles(current.FullName, "package.blood", SearchOption.TopDirectoryOnly).Any())
            {
                return current.FullName;
            }

            var nested = Path.Combine(current.FullName, "pkg");
            if (Directory.Exists(nested)
                && Directory.EnumerateFiles(nested, "package.blood", SearchOption.AllDirectories).Any())
            {
                return nested;
            }

            current = current.Parent;
        }

        return packageDirectory;
    }

    private static Dictionary<string, PackageManifest> BuildIndex(string packageRoot)
    {
        var index = new Dictionary<string, PackageManifest>(StringComparer.Ordinal);
        foreach (var manifestPath in Directory.GetFiles(packageRoot, "package.blood", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(packageRoot, manifestPath);
            if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => segment is "target" or "bin" or "obj" or ".git" or ".blood-dotnet"))
            {
                continue;
            }

            var manifest = ParseManifest(manifestPath);
            index.TryAdd(manifest.Name, manifest);
        }

        return index;
    }

    internal static PackageManifest ParseManifest(string manifestPath)
    {
        var source = File.ReadAllText(manifestPath, Encoding.UTF8);
        var tokens = new Lexer(manifestPath, source).Lex();
        var package = -1;
        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            if (tokens[i].Kind == TokenKind.Identifier && tokens[i].Text == "Package"
                && tokens[i + 1].Kind == TokenKind.LBrace)
            {
                package = i;
                break;
            }
        }

        if (package < 0 || package + 1 >= tokens.Count)
        {
            throw new InvalidOperationException($"invalid Blood package manifest: {manifestPath}");
        }

        string? name = null;
        var sourceRoot = ".";
        var dependencies = new List<string>();
        var testDependencies = new List<string>();
        var unloaded = new List<string>();
        var index = package + 1;
        var depth = 0;
        while (index < tokens.Count)
        {
            var token = tokens[index];
            if (token.Kind == TokenKind.LBrace)
            {
                depth++;
                index++;
                continue;
            }

            if (token.Kind == TokenKind.RBrace)
            {
                depth--;
                index++;
                if (depth == 0)
                {
                    break;
                }

                continue;
            }

            if (depth == 1 && token.Kind == TokenKind.Identifier
                && index + 2 < tokens.Count && tokens[index + 1].Kind == TokenKind.Colon)
            {
                if (token.Text == "name" && tokens[index + 2].Kind == TokenKind.String)
                {
                    name = LexerDecode(tokens[index + 2].Text);
                    index += 3;
                    continue;
                }

                if (token.Text == "src" && tokens[index + 2].Kind == TokenKind.String)
                {
                    sourceRoot = LexerDecode(tokens[index + 2].Text);
                    index += 3;
                    continue;
                }

                if (token.Text is "deps" or "test_deps" && tokens[index + 2].Kind == TokenKind.LBracket)
                {
                    var target = token.Text == "deps" ? dependencies : testDependencies;
                    index = ReadDependencyNames(tokens, index + 2, target);
                    continue;
                }

                if (token.Text == "unloaded" && tokens[index + 2].Kind == TokenKind.LBracket)
                {
                    index = ReadStringList(tokens, index + 2, unloaded);
                    continue;
                }
            }

            index++;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException($"Blood package manifest has no name: {manifestPath}");
        }

        return new PackageManifest(
            Path.GetDirectoryName(manifestPath)!,
            name,
            sourceRoot,
            dependencies,
            testDependencies,
            unloaded);
    }

    private static int ReadDependencyNames(IReadOnlyList<Token> tokens, int openBracket, List<string> dependencies)
    {
        return ReadBracketedStrings(tokens, openBracket, (list, index) =>
        {
            if (tokens[index].Kind == TokenKind.Identifier && tokens[index].Text == "name"
                && index + 2 < tokens.Count
                && tokens[index + 1].Kind == TokenKind.Colon
                && tokens[index + 2].Kind == TokenKind.String)
            {
                list.Add(LexerDecode(tokens[index + 2].Text));
                return index + 3;
            }

            return index + 1;
        }, dependencies);
    }

    private static int ReadStringList(IReadOnlyList<Token> tokens, int openBracket, List<string> values)
    {
        return ReadBracketedStrings(tokens, openBracket, (list, index) =>
        {
            if (tokens[index].Kind == TokenKind.String)
            {
                list.Add(LexerDecode(tokens[index].Text));
                return index + 1;
            }

            return index + 1;
        }, values);
    }

    private static int ReadBracketedStrings(
        IReadOnlyList<Token> tokens,
        int openBracket,
        Func<List<string>, int, int> visit,
        List<string> target)
    {
        var depth = 0;
        var index = openBracket;
        while (index < tokens.Count)
        {
            if (tokens[index].Kind == TokenKind.LBracket)
            {
                depth++;
                index++;
                continue;
            }

            if (tokens[index].Kind == TokenKind.RBracket)
            {
                depth--;
                index++;
                if (depth == 0)
                {
                    return index;
                }

                continue;
            }

            index = visit(target, index);
        }

        return index;
    }

    private static string LexerDecode(string raw) => Parser.DecodeString(raw, false);

    private static bool IsWithin(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return relative == "." || (!relative.StartsWith("..", StringComparison.Ordinal)
            && !Path.IsPathRooted(relative));
    }
}
