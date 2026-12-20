namespace Grace.Server.Tests

open NUnit.Framework
open System
open System.IO
open System.Text.RegularExpressions
open System.Xml.Linq

/// Executable project-boundary tests enforcing the separation between pure unit/auth tests and Aspire-hosted server tests.
[<Parallelizable(ParallelScope.All)>]
type ProjectBoundaryUnitTests() =

    let unitTestsDir = __SOURCE_DIRECTORY__
    let srcRoot = Path.GetFullPath(Path.Combine(unitTestsDir, ".."))
    let unitTestsProjPath = Path.Combine(unitTestsDir, "Grace.Server.Unit.Tests.fsproj")
    let authTestsProjPath = Path.Combine(srcRoot, "Grace.Authorization.Tests", "Grace.Authorization.Tests.fsproj")

    let getProjectReferences (fsprojPath: string) =
        let document = XDocument.Load(fsprojPath)

        document.Descendants(XName.Get("ProjectReference"))
        |> Seq.choose (fun element ->
            match element.Attribute(XName.Get("Include")) with
            | null -> None
            | attr -> Some attr.Value)
        |> Seq.toArray

    /// Enforces that Grace.Server.Unit.Tests stays free of Aspire, AppHost, and hosted server test dependencies.
    [<Test>]
    member _.ServerUnitTestsHasNoAspireOrHostedTestReferences() =
        let refs = getProjectReferences unitTestsProjPath

        let forbiddenRefs =
            refs
            |> Array.filter (fun includePath ->
                includePath.Contains("Grace.Aspire.AppHost", StringComparison.OrdinalIgnoreCase)
                || includePath.Contains("Grace.Server.Tests", StringComparison.OrdinalIgnoreCase))

        Assert.That(forbiddenRefs, Is.Empty, $"""Grace.Server.Unit.Tests must not reference Aspire or hosted tests: {String.Join(", ", forbiddenRefs)}""")

        let selfFile = Path.GetFullPath(Path.Combine(unitTestsDir, "ProjectBoundary.Unit.Tests.fs"))
        let forbiddenSymbolPattern = Regex(@"\b(?:AspireTestHost|Grace\.Server\.Tests\.Services)\b")

        let sourceMatches =
            [
                for path in Directory.EnumerateFiles(unitTestsDir, "*.fs", SearchOption.AllDirectories) do
                    if
                        not
                            (
                                path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                                || path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                                || String.Equals(Path.GetFullPath(path), selfFile, StringComparison.OrdinalIgnoreCase)
                            )
                    then
                        let lines = File.ReadAllLines(path)

                        for index in 0 .. lines.Length - 1 do
                            let line = lines[index]

                            if
                                not
                                    (
                                        line
                                            .TrimStart()
                                            .StartsWith("//", StringComparison.Ordinal)
                                    )
                                && forbiddenSymbolPattern.IsMatch(line)
                            then
                                yield $"{Path.GetRelativePath(unitTestsDir, path)}:{index + 1}: {line.Trim()}"
            ]

        Assert.That(
            sourceMatches,
            Is.Empty,
            $"""Grace.Server.Unit.Tests must not use AspireTestHost or Grace.Server.Tests.Services:{Environment.NewLine}{String.Join(Environment.NewLine, sourceMatches)}"""
        )

    /// Enforces that every .fs file in Grace.Server.Unit.Tests is compiled so the Fast validation filter never misses a file.
    [<Test>]
    member _.AllServerUnitTestSourceFilesAreIncludedInProject() =
        let document = XDocument.Load(unitTestsProjPath)

        let compiledFiles =
            document.Descendants(XName.Get("Compile"))
            |> Seq.choose (fun element ->
                match element.Attribute(XName.Get("Include")) with
                | null -> None
                | attr -> Some(Path.GetFullPath(Path.Combine(unitTestsDir, attr.Value))))
            |> Set.ofSeq

        let diskFiles =
            Directory.EnumerateFiles(unitTestsDir, "*.fs", SearchOption.AllDirectories)
            |> Seq.filter (fun path ->
                not (
                    path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                    || path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                ))
            |> Seq.map Path.GetFullPath
            |> Set.ofSeq

        let missingFromProject =
            Set.difference diskFiles compiledFiles
            |> Set.map (fun path -> Path.GetRelativePath(unitTestsDir, path))

        Assert.That(
            missingFromProject,
            Is.Empty,
            $"""Every .fs file in Grace.Server.Unit.Tests must be included in Grace.Server.Unit.Tests.fsproj: {String.Join(", ", missingFromProject)}"""
        )

    /// Enforces that Grace.Authorization.Tests stays deterministic and independent of Aspire/hosted test harnesses.
    [<Test>]
    member _.AuthorizationTestsHasNoAspireOrHostedReferences() =
        let refs = getProjectReferences authTestsProjPath

        let forbiddenRefs =
            refs
            |> Array.filter (fun includePath ->
                includePath.Contains("Grace.Aspire.AppHost", StringComparison.OrdinalIgnoreCase)
                || includePath.Contains("Grace.Server.Tests", StringComparison.OrdinalIgnoreCase))

        Assert.That(forbiddenRefs, Is.Empty, $"""Grace.Authorization.Tests must not reference Aspire or hosted tests: {String.Join(", ", forbiddenRefs)}""")
