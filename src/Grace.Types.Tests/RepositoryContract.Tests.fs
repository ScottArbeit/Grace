namespace Grace.Types.Tests

open Markdig
open Markdig.Syntax
open Markdig.Syntax.Inlines
open NUnit.Framework
open System
open System.IO
open System.Reflection
open System.Text
open System.Text.RegularExpressions

/// Executable repository contract tests that enforce architectural and coding rules previously kept only in prose.
[<Parallelizable(ParallelScope.All)>]
type RepositoryContractTests() =

    static let srcRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
    static let repoRoot = Path.GetFullPath(Path.Combine(srcRoot, ".."))

    static let hasProjectFile (directoryPath: string) =
        not (Seq.isEmpty (Directory.EnumerateFiles(directoryPath, "*.fsproj")))
        || not (Seq.isEmpty (Directory.EnumerateFiles(directoryPath, "*.csproj")))

    static let productionProjects =
        Directory.EnumerateDirectories(srcRoot)
        |> Seq.filter (fun dirPath ->
            let name = Path.GetFileName(dirPath)

            not (name.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase))
            && hasProjectFile dirPath)
        |> Seq.map Path.GetFileName
        |> Seq.sort
        |> Seq.toArray

    let relativePath (path: string) =
        Path
            .GetRelativePath(repoRoot, path)
            .Replace('\\', '/')

    /// Strips F# comments (`//`, nested `(* ... *)`) and optionally string/char literals while preserving newlines so line
    /// numbers remain accurate for diagnostics. Fails, naming `path`, when a block comment never closes.
    let stripFSharpTrivia (stripStringLiterals: bool) (path: string) (source: string) =
        let len = source.Length
        let sb = StringBuilder(len)

        let emitChar (c: char) =
            if c = '\n' then sb.Append('\n') |> ignore
            elif stripStringLiterals then sb.Append(' ') |> ignore

        let emitRaw (c: char) = sb.Append(c) |> ignore

        let rec skipLineComment i =
            if i >= len then
                len
            elif source[i] = '\n' then
                sb.Append('\n') |> ignore
                i + 1
            else
                skipLineComment (i + 1)

        let rec skipTripleQuote (emitFn: char -> unit) i =
            if i >= len then
                len
            elif i + 2 < len
                 && source[i] = '"'
                 && source[i + 1] = '"'
                 && source[i + 2] = '"' then
                emitFn '"'
                emitFn '"'
                emitFn '"'
                i + 3
            else
                emitFn source[i]
                skipTripleQuote emitFn (i + 1)

        let rec skipVerbatimQuote (emitFn: char -> unit) i =
            if i >= len then
                len
            elif source[i] = '"' then
                emitFn '"'

                if i + 1 < len && source[i + 1] = '"' then
                    emitFn '"'
                    skipVerbatimQuote emitFn (i + 2)
                else
                    i + 1
            else
                emitFn source[i]
                skipVerbatimQuote emitFn (i + 1)

        let rec skipNormalQuote (emitFn: char -> unit) i =
            if i >= len then
                len
            elif source[i] = '\\' && i + 1 < len then
                emitFn source[i]
                emitFn source[i + 1]
                skipNormalQuote emitFn (i + 2)
            elif source[i] = '"' then
                emitFn '"'
                i + 1
            else
                emitFn source[i]
                skipNormalQuote emitFn (i + 1)

        let trySkipCharLiteral i =
            if i + 2 < len && source[i] = '\'' then
                if source[i + 1] <> '\\'
                   && source[i + 1] <> '\''
                   && source[i + 1] <> '\n'
                   && source[i + 2] = '\'' then
                    Some(i + 3)
                elif source[i + 1] = '\\' then
                    // The character after the backslash belongs to the escape, even when it is a quote.
                    let mutable j = i + 3

                    while j < len
                          && j < i + 12
                          && source[j] <> '\''
                          && source[j] <> '\n' do
                        j <- j + 1

                    if j < len && source[j] = '\'' then Some(j + 1) else None
                else
                    None
            else
                None

        /// Reports whether `(*)`, the multiplication operator rather than a comment start, is at `i`.
        let isMultiplyOperator i = String.CompareOrdinal(source, i, "(*)", 0, 3) = 0

        /// Skips the comment that opens at `start`. F# reads text and character literals inside comments as literals, so
        /// comment markers inside them do not count.
        let skipBlockComment start =
            let emitNewline c = if c = '\n' then sb.Append('\n') |> ignore

            let rec skip depth i =
                if depth = 0 then
                    i
                elif i >= len then
                    let line = source.Substring(0, start).Split('\n').Length

                    failwith $"{relativePath path}:{line}: the block comment that starts here never closes."
                elif isMultiplyOperator i then
                    skip depth (i + 3)
                elif String.CompareOrdinal(source, i, "(*", 0, 2) = 0 then
                    skip (depth + 1) (i + 2)
                elif String.CompareOrdinal(source, i, "*)", 0, 2) = 0 then
                    skip (depth - 1) (i + 2)
                elif String.CompareOrdinal(source, i, "\"\"\"", 0, 3) = 0 then
                    skip depth (skipTripleQuote emitNewline (i + 3))
                elif String.CompareOrdinal(source, i, "@\"", 0, 2) = 0 then
                    skip depth (skipVerbatimQuote emitNewline (i + 2))
                elif source[i] = '"' then
                    skip depth (skipNormalQuote emitNewline (i + 1))
                else
                    match trySkipCharLiteral i with
                    | Some next -> skip depth next
                    | None ->
                        emitNewline source[i]
                        skip depth (i + 1)

            skip 1 (start + 2)

        let rec scanCode stopOnCloseBrace braceDepth i =
            if i >= len then
                len
            elif stopOnCloseBrace
                 && source[i] = '}'
                 && braceDepth = 1 then
                sb.Append(' ') |> ignore
                i + 1
            elif stopOnCloseBrace && source[i] = '{' then
                sb.Append('{') |> ignore
                scanCode true (braceDepth + 1) (i + 1)
            elif stopOnCloseBrace && source[i] = '}' then
                sb.Append('}') |> ignore
                scanCode true (braceDepth - 1) (i + 1)
            elif i + 1 < len
                 && source[i] = '/'
                 && source[i + 1] = '/' then
                let next = skipLineComment (i + 2)
                scanCode stopOnCloseBrace braceDepth next
            elif isMultiplyOperator i then
                sb.Append("(*)") |> ignore
                scanCode stopOnCloseBrace braceDepth (i + 3)
            elif i + 1 < len
                 && source[i] = '('
                 && source[i + 1] = '*' then
                let next = skipBlockComment i
                scanCode stopOnCloseBrace braceDepth next
            elif i + 1 < len
                 && source[i] = '$'
                 && source[i + 1] = '"' then
                let isTriple =
                    i + 3 < len
                    && source[i + 2] = '"'
                    && source[i + 3] = '"'

                if isTriple then
                    if not stripStringLiterals then
                        sb.Append("$") |> ignore
                        sb.Append("\"\"\"") |> ignore
                    else
                        sb.Append(" ") |> ignore

                    let next = scanInterpolated true false (i + 4)
                    scanCode stopOnCloseBrace braceDepth next
                else
                    if not stripStringLiterals then
                        sb.Append("$\"") |> ignore
                    else
                        sb.Append(" ") |> ignore

                    let next = scanInterpolated false false (i + 2)
                    scanCode stopOnCloseBrace braceDepth next
            elif i + 2 < len
                 && ((source[i] = '$'
                      && source[i + 1] = '@'
                      && source[i + 2] = '"')
                     || (source[i] = '@'
                         && source[i + 1] = '$'
                         && source[i + 2] = '"')) then
                if not stripStringLiterals then
                    sb.Append(source.Substring(i, 3)) |> ignore
                else
                    sb.Append(" ") |> ignore

                let next = scanInterpolated false true (i + 3)
                scanCode stopOnCloseBrace braceDepth next
            elif i + 2 < len
                 && source[i] = '"'
                 && source[i + 1] = '"'
                 && source[i + 2] = '"' then
                let emitFn = if stripStringLiterals then emitChar else emitRaw
                emitFn '"'
                emitFn '"'
                emitFn '"'
                let next = skipTripleQuote emitFn (i + 3)
                scanCode stopOnCloseBrace braceDepth next
            elif i + 1 < len
                 && source[i] = '@'
                 && source[i + 1] = '"' then
                let emitFn = if stripStringLiterals then emitChar else emitRaw
                emitFn '@'
                emitFn '"'
                let next = skipVerbatimQuote emitFn (i + 2)
                scanCode stopOnCloseBrace braceDepth next
            elif source[i] = '"' then
                let emitFn = if stripStringLiterals then emitChar else emitRaw
                emitFn '"'
                let next = skipNormalQuote emitFn (i + 1)
                scanCode stopOnCloseBrace braceDepth next
            else
                match trySkipCharLiteral i with
                | Some next ->
                    if stripStringLiterals then
                        sb.Append(' ') |> ignore
                    else
                        sb.Append(source, i, next - i) |> ignore

                    scanCode stopOnCloseBrace braceDepth next
                | None ->
                    sb.Append(source[i]) |> ignore
                    scanCode stopOnCloseBrace braceDepth (i + 1)

        and scanInterpolated isTriple isVerbatim i =
            let emitFn = if stripStringLiterals then emitChar else emitRaw

            if i >= len then
                len
            elif isTriple
                 && i + 2 < len
                 && source[i] = '"'
                 && source[i + 1] = '"'
                 && source[i + 2] = '"' then
                emitFn '"'
                emitFn '"'
                emitFn '"'
                i + 3
            elif not isTriple && isVerbatim && source[i] = '"' then
                emitFn '"'

                if i + 1 < len && source[i + 1] = '"' then
                    emitFn '"'
                    scanInterpolated isTriple isVerbatim (i + 2)
                else
                    i + 1
            elif not isTriple
                 && not isVerbatim
                 && source[i] = '\\'
                 && i + 1 < len then
                emitFn source[i]
                emitFn source[i + 1]
                scanInterpolated isTriple isVerbatim (i + 2)
            elif not isTriple && not isVerbatim && source[i] = '"' then
                emitFn '"'
                i + 1
            elif source[i] = '{' then
                if i + 1 < len && source[i + 1] = '{' then
                    emitFn '{'
                    emitFn '{'
                    scanInterpolated isTriple isVerbatim (i + 2)
                else
                    sb.Append(' ') |> ignore
                    let next = scanCode true 1 (i + 1)
                    scanInterpolated isTriple isVerbatim next
            else
                emitFn source[i]
                scanInterpolated isTriple isVerbatim (i + 1)

        scanCode false 0 0 |> ignore
        sb.ToString()

    /// Strips C# comments (`//`, `/* ... */`) while preserving newlines.
    let stripCSharpComments (source: string) =
        let len = source.Length
        let sb = StringBuilder(len)
        let mutable i = 0
        let mutable inString = false
        let mutable inVerbatim = false
        let mutable inLineComment = false
        let mutable inBlockComment = false

        while i < len do
            let c = source[i]

            if inLineComment then
                if c = '\n' then
                    sb.Append('\n') |> ignore
                    inLineComment <- false
            elif inBlockComment then
                if c = '\n' then
                    sb.Append('\n') |> ignore
                elif c = '*' && i + 1 < len && source[i + 1] = '/' then
                    inBlockComment <- false
                    i <- i + 1
            elif inVerbatim then
                sb.Append(c) |> ignore

                if c = '"' then
                    if i + 1 < len && source[i + 1] = '"' then
                        sb.Append('"') |> ignore
                        i <- i + 1
                    else
                        inVerbatim <- false
            elif inString then
                sb.Append(c) |> ignore

                if c = '\\' && i + 1 < len then
                    sb.Append(source[i + 1]) |> ignore
                    i <- i + 1
                elif c = '"' then
                    inString <- false
            else if c = '/' && i + 1 < len && source[i + 1] = '/' then
                inLineComment <- true
                i <- i + 1
            elif c = '/' && i + 1 < len && source[i + 1] = '*' then
                inBlockComment <- true
                i <- i + 1
            elif c = '@' && i + 1 < len && source[i + 1] = '"' then
                sb.Append("@\"") |> ignore
                inVerbatim <- true
                i <- i + 1
            elif c = '"' then
                sb.Append('"') |> ignore
                inString <- true
            else
                sb.Append(c) |> ignore

            i <- i + 1

        sb.ToString()

    let isBuildArtifactPath (path: string) =
        path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
        || path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)

    let enumerateFiles (root: string) (pattern: string) =
        Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories)
        |> Seq.filter (fun path -> not (isBuildArtifactPath path))
        |> Seq.sort
        |> Seq.toArray

    let findMatches (paths: string seq) (transform: string -> string -> string) (pattern: Regex) =
        [
            for path in paths do
                let text = File.ReadAllText(path) |> transform path
                let lines = text.Split('\n')

                for index in 0 .. lines.Length - 1 do
                    let line = lines[index]

                    if pattern.IsMatch(line) then
                        yield $"{relativePath path}:{index + 1}: {line.Trim()}"
        ]

    let referencesDeletedGuide (documentPath: string) (text: string) =
        let rootedGuide = Regex(@"(?:skills[\\/]grace[\\/]|src[\\/](?:[^\\/]+[\\/])*AGENTS\.md)", RegexOptions.IgnoreCase)
        let pathToken = Regex(@"(?:\.{1,2}[\\/]|(?:src|skills)[\\/])[^\s""'<>()\x60]+", RegexOptions.IgnoreCase)
        let markdownLink = Regex(@"\]\(\s*<?(?<target>[^)\s<>]+)")
        let referenceLink = Regex(@"^\s*\[[^\]]+\]:\s*<?(?<target>[^\s<>]+)", RegexOptions.Multiline)
        let quotedGuide = Regex(@"[""'](?<target>[^""'\s]*AGENTS\.md(?:[?#][^""'\s]*)?)[""']", RegexOptions.IgnoreCase)

        let targets =
            seq {
                if Path
                    .GetExtension(documentPath)
                       .Equals(".toml", StringComparison.OrdinalIgnoreCase) then
                    for candidate in pathToken.Matches(text) |> Seq.cast<Match> do
                        yield candidate.Value

                    for pattern in
                        [
                            markdownLink
                            referenceLink
                            quotedGuide
                        ] do
                        for candidate in pattern.Matches(text) |> Seq.cast<Match> do
                            yield candidate.Groups["target"].Value
                else
                    let document = Markdown.Parse(text)

                    for link in document.Descendants<LinkInline>() do
                        if not (isNull link.Url) then yield link.Url

                    // Definitions can be unused and are stored separately from the block tree.
                    let definitions = document.GetLinkReferenceDefinitions(false)

                    if not (isNull definitions) then
                        for definition in definitions do
                            match definition with
                            | :? LinkReferenceDefinition as link when not (isNull link.Url) -> yield Markdig.Helpers.HtmlHelper.Unescape(link.Url, false)
                            | _ -> ()
            }
        // Preserve the existing rooted literal-reference rule within each line.
        // Relative Markdown references come from destinations, not titles or prose fragments.
        (text.Split('\n')
         |> Array.exists (fun line -> rootedGuide.IsMatch(line)))
        || (targets
            |> Seq.exists (fun raw ->
                let pathAndSuffix =
                    Uri
                        .UnescapeDataString(raw.TrimEnd('.', ',', ';'))
                        .Split([| '#'; '?' |])

                let token = pathAndSuffix[ 0 ].Replace('\\', '/')
                let mutable absoluteUri = Unchecked.defaultof<Uri>

                let isRemote =
                    Uri.TryCreate(token, UriKind.Absolute, &absoluteUri)
                    && not absoluteUri.IsFile

                if isRemote then
                    false
                elif
                    not
                        (
                            token.EndsWith("AGENTS.md", StringComparison.OrdinalIgnoreCase)
                            || token.Contains("skills/grace", StringComparison.OrdinalIgnoreCase)
                        )
                then
                    false
                else
                    let target = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(documentPath), token))

                    let relative =
                        Path
                            .GetRelativePath(repoRoot, target)
                            .Replace('\\', '/')

                    relative.StartsWith("skills/grace/", StringComparison.OrdinalIgnoreCase)
                    || (relative.StartsWith("src/", StringComparison.OrdinalIgnoreCase)
                        && Path
                            .GetFileName(target)
                            .Equals("AGENTS.md", StringComparison.OrdinalIgnoreCase))))

    /// Checks that valid F# which resembles a comment or string start does not hide the code after it.
    [<TestCase("let product = List.reduce (*) factors")>]
    [<TestCase("let quote = '\"'\nlet sql = \"SELECT COUNT(*) FROM Files\"")>]
    [<TestCase("let quotes = ['\\'';'\"']")>]
    [<TestCase("(* outer (* inner *) outer *)")>]
    [<TestCase("(* multiply with (*) here *)")>]
    [<TestCase("(* '\"' and @\"\\\" and \"\"\" \" (*\"\"\" *)")>]
    member _.FSharpScannerReadsCodeAfter(precedingCode: string) =
        for stripStringLiterals in [ false; true ] do
            let source = $"{precedingCode}\nlet visible = 1 (* hidden *)"

            let lines =
                (stripFSharpTrivia stripStringLiterals "Sample.fs" source)
                    .Split('\n')

            Assert.That(lines.Length, Is.EqualTo(source.Split('\n').Length))
            Assert.That(lines[ lines.Length - 1 ].Trim(), Is.EqualTo "let visible = 1", $"stripStringLiterals = {stripStringLiterals}")

    /// Checks that names inside real comments and text stay out of the scanned code.
    [<TestCase("(* outer (* hidden *) hidden\n hidden *)")>]
    [<TestCase("(* \"*)\" hidden *)")>]
    [<TestCase("// hidden (*")>]
    [<TestCase("let text = \"hidden (*\"")>]
    [<TestCase("let text = @\"hidden\\\"")>]
    [<TestCase("let text = \"\"\"hidden \" (*\"\"\"")>]
    member _.FSharpScannerIgnoresCommentsAndText(source: string) =
        let stripped = stripFSharpTrivia true "Sample.fs" $"{source}\nlet visible = 1"
        Assert.That(stripped, Does.Not.Contain "hidden")
        Assert.That(stripped, Does.EndWith "\nlet visible = 1")

    /// Checks that a comment left open fails with the file and the line where the comment starts.
    [<TestCase("let a = 1\n(* open")>]
    [<TestCase("let a = 1\n(* outer (* inner *)\nlet b = 2")>]
    member _.FSharpScannerRejectsUnclosedComment(source: string) =
        for stripStringLiterals in [ false; true ] do
            let error =
                Assert.Throws<Exception> (fun () ->
                    stripFSharpTrivia stripStringLiterals (Path.Combine(srcRoot, "Sample.fs")) source
                    |> ignore)

            Assert.That(error.Message, Does.Contain "src/Sample.fs:2:")

    /// Enforces that Grace.Types stays independent of ASP.NET Core and Giraffe, and prevents new System.Net.Http usage outside grandfathered PromotionSet.Types.fs.
    [<Test>]
    member _.GraceTypesHasNoHttpOrAspNetCoreDependencies() =
        let graceTypesAssembly = Assembly.Load("Grace.Types")
        Assert.That(graceTypesAssembly.GetName().Name, Is.EqualTo("Grace.Types"))

        let allReferencedAssemblies = graceTypesAssembly.GetReferencedAssemblies()
        Assert.That(allReferencedAssemblies, Is.Not.Empty)

        let referencedAssemblies =
            allReferencedAssemblies
            |> Array.map (fun assembly -> assembly.Name)
            |> Array.filter (fun name ->
                name.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Giraffe", StringComparison.OrdinalIgnoreCase))

        Assert.That(referencedAssemblies, Is.Empty, $"""Grace.Types must not reference ASP.NET Core or Giraffe: {String.Join(", ", referencedAssemblies)}""")

        let typesFiles = enumerateFiles (Path.Combine(srcRoot, "Grace.Types")) "*.fs"

        let aspNetMatches = findMatches typesFiles (stripFSharpTrivia true) (Regex(@"\b(?:Microsoft\.AspNetCore|Giraffe)\b"))

        Assert.That(
            aspNetMatches,
            Is.Empty,
            $"""Grace.Types must stay free of ASP.NET Core and Giraffe:{Environment.NewLine}{String.Join(Environment.NewLine, aspNetMatches)}"""
        )

        // PromotionSet.Types.fs grandfathers OpenRouterConflictResolutionModelProvider until moved out in its own refactor.
        let nonGrandfatheredTypesFiles =
            typesFiles
            |> Array.filter (fun path ->
                not (
                    Path
                        .GetFileName(path)
                        .Equals("PromotionSet.Types.fs", StringComparison.OrdinalIgnoreCase)
                ))

        let netHttpMatches = findMatches nonGrandfatheredTypesFiles (stripFSharpTrivia true) (Regex(@"\bSystem\.Net\.Http\b"))

        Assert.That(
            netHttpMatches,
            Is.Empty,
            $"""New Grace.Types files must not introduce System.Net.Http dependencies:{Environment.NewLine}{String.Join(Environment.NewLine, netHttpMatches)}"""
        )

    /// Enforces modern F# indexing syntax (`x[i]` rather than `x.[i]`) across src/.
    [<Test>]
    member _.FSharpSourcesUseModernIndexerSyntax() =
        let fsFiles = enumerateFiles srcRoot "*.fs"

        let matches = findMatches fsFiles (stripFSharpTrivia true) (Regex(@"[A-Za-z0-9_\)\]]\.\["))

        Assert.That(
            matches,
            Is.Empty,
            $"""Use modern F# indexer syntax x[i] instead of x.[i]:{Environment.NewLine}{String.Join(Environment.NewLine, matches)}"""
        )

    /// Enforces that FS3511 is fixed rather than suppressed anywhere in src/.
    [<Test>]
    member _.NoProjectOrSourceSuppressesFS3511() =
        let fsFiles = enumerateFiles srcRoot "*.fs"

        let fsMatches = findMatches fsFiles (stripFSharpTrivia false) (Regex(@"^\s*#nowarn\b.*3511"))

        let projectFiles =
            Seq.append
                (enumerateFiles srcRoot "*.fsproj")
                [|
                    Path.Combine(srcRoot, "Directory.Build.props")
                |]

        let projectMatches = findMatches projectFiles (fun _ content -> content.Replace("\r\n", "\n")) (Regex(@"<NoWarn>[^<]*3511"))

        let matches = fsMatches @ projectMatches

        Assert.That(
            matches,
            Is.Empty,
            $"""Do not suppress FS3511; restructure task expressions instead:{Environment.NewLine}{String.Join(Environment.NewLine, matches)}"""
        )

    /// Enforces that production F# code uses task { } rather than async { }.
    [<Test>]
    member _.ProductionFSharpCodeUsesTaskInsteadOfAsync() =
        Assert.That(productionProjects, Does.Contain("Grace.Server"))
        Assert.That(productionProjects, Does.Contain("Grace.CLI"))

        let fsFiles =
            productionProjects
            |> Array.collect (fun project ->
                let dir = Path.Combine(srcRoot, project)
                if Directory.Exists(dir) then enumerateFiles dir "*.fs" else Array.empty)

        let matches = findMatches fsFiles (stripFSharpTrivia true) (Regex(@"\basync\s*\{"))

        Assert.That(
            matches,
            Is.Empty,
            $"""Use task {{ }} instead of async {{ }} in production code:{Environment.NewLine}{String.Join(Environment.NewLine, matches)}"""
        )

    /// Enforces that Grace environment variable lookups in production code use Constants.EnvironmentVariables.
    [<Test>]
    member _.ProductionCodeUsesConstantsForGraceEnvironmentVariables() =
        Assert.That(productionProjects, Does.Contain("Grace.Server"))
        Assert.That(productionProjects, Does.Contain("Grace.CLI"))

        let prodFiles =
            productionProjects
            |> Array.collect (fun project ->
                let dir = Path.Combine(srcRoot, project)

                if Directory.Exists(dir) then
                    Array.append (enumerateFiles dir "*.fs") (enumerateFiles dir "*.cs")
                else
                    Array.empty)
            |> Array.filter (fun path -> not (path.EndsWith("Constants.Shared.fs", StringComparison.OrdinalIgnoreCase)))

        let pattern = Regex(@"Environment\.GetEnvironmentVariable\s*\(?\s*""(?:grace__|GRACE_)")

        let matches =
            [
                for path in prodFiles do
                    let text =
                        if path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) then
                            File.ReadAllText(path) |> stripCSharpComments
                        else
                            File.ReadAllText(path)
                            |> stripFSharpTrivia false path

                    let lines = text.Split('\n')

                    for index in 0 .. lines.Length - 1 do
                        if pattern.IsMatch(lines[index]) then
                            yield $"{relativePath path}:{index + 1}: {lines[ index ].Trim()}"
            ]

        Assert.That(
            matches,
            Is.Empty,
            $"""Use Constants.EnvironmentVariables instead of raw GRACE_* / grace__* strings:{Environment.NewLine}{String.Join(Environment.NewLine, matches)}"""
        )

    /// Enforces that Grace.Server uses ActorProxy helpers rather than raw IGrainFactory.GetGrain<...> calls so CorrelationId is preserved.
    [<Test>]
    member _.GraceServerUsesActorProxyHelpersInsteadOfRawGetGrain() =
        let serverFiles = enumerateFiles (Path.Combine(srcRoot, "Grace.Server")) "*.fs"

        let matches = findMatches serverFiles (stripFSharpTrivia true) (Regex(@"\.GetGrain<"))

        Assert.That(
            matches,
            Is.Empty,
            $"""Use ActorProxy.*.CreateActorProxy instead of raw .GetGrain<...>:{Environment.NewLine}{String.Join(Environment.NewLine, matches)}"""
        )

    /// Enforces that server stop/restart orchestration in Grace.Server.Tests stays in SharedGraceServerRestartScenarios or measurement suites.
    [<Test>]
    member _.GraceServerTestsRestartServerOnlyViaSharedScenariosOrMeasurements() =
        let serverTestDir = Path.Combine(srcRoot, "Grace.Server.Tests")

        let files =
            enumerateFiles serverTestDir "*.fs"
            |> Array.filter (fun path ->
                let fileName = Path.GetFileName(path)

                not (fileName.Equals("AspireTestHost.fs", StringComparison.OrdinalIgnoreCase))
                && not (fileName.Equals("RestartDurability.Server.Tests.fs", StringComparison.OrdinalIgnoreCase))
                && not (fileName.EndsWith(".Measurement.Tests.fs", StringComparison.OrdinalIgnoreCase)))

        let matches =
            findMatches
                files
                (stripFSharpTrivia true)
                (Regex(
                    @"\b(?:stopGraceServerAsync|restartGraceServerAsync|restartGraceServerWithEvidenceAsync|restartGraceServerWithOfflinePreparationAsync)\b"
                ))

        Assert.That(
            matches,
            Is.Empty,
            $"""Use SharedGraceServerRestartScenarios for server stop/restart tests:{Environment.NewLine}{String.Join(Environment.NewLine, matches)}"""
        )

    [<TestCase("src/docs/ENVIRONMENT.md", "[old](../Grace.Server/AGENTS.md)", true)>]
    [<TestCase("src/docs/ENVIRONMENT.md", "[old](../AGENTS.md)", true)>]
    [<TestCase("src/docs/ENVIRONMENT.md", "[old](../../skills/grace/SKILL.md)", true)>]
    [<TestCase("src/docs/settings.toml", "old = '..\\Grace.Server\\AGENTS.md'", true)>]
    [<TestCase("src/docs/ENVIRONMENT.md", "[root](../../AGENTS.md)", false)>]
    [<TestCase("AGENTS.md", "[guide](CONTRIBUTING.md)", false)>]
    [<TestCase("src/Grace.Server/README.md", "[old](AGENTS.md)", true)>]
    [<TestCase("src/Grace.Server/README.md", "[old](<AGENTS.md>)", true)>]
    [<TestCase("src/Grace.Server/README.md", "[old]: AGENTS.md", true)>]
    [<TestCase("src/Grace.Server/settings.toml", "guide = 'AGENTS.md'", true)>]
    [<TestCase("src/Grace.Server/README.md", "[old](AGENTS%2Emd)", true)>]
    [<TestCase("AGENTS.md", "[root](AGENTS.md)", false)>]
    [<TestCase("src/Grace.Server/README.md", "[Guide][old]\n\n[old]:\n  AGENTS.md", true)>]
    [<TestCase("README.md", "[Guide][old]\n\n[old]:\n  AGENTS.md", false)>]
    [<TestCase("src/Grace.Server/README.md", "[Remote](https://example.org/AGENTS.md \"AGENTS.md\")", false)>]
    [<TestCase("README.md", "The implementation is under src/.\n\n[Root instructions](./AGENTS.md)", false)>]
    [<TestCase("src/Grace.Server/README.md", "[Remote](https://example.org/guide \"./AGENTS.md\")", false)>]
    [<TestCase("src/Grace.Server/README.md", "> [Guide][old]\n>\n> [old]: ./AGENTS.md", true)>]
    [<TestCase("src/Grace.Server/README.md", "[Guide][old]\n\n- [old]: ./AGENTS.md", true)>]
    [<TestCase("src/Grace.Server/README.md", "[Root guide](../../AGENTS.md)\n\n```markdown\n> [old]: ./AGENTS.md\n```", false)>]
    [<TestCase("src/Grace.Server/README.md", "    [old](./AGENTS.md)", false)>]
    [<TestCase("src/Grace.Server/README.md", "`[old](./AGENTS.md)`", false)>]
    [<TestCase("src/Grace.Server/README.md", "\\[old](./AGENTS.md)", false)>]
    [<TestCase("src/Grace.Server/README.md", "```markdown\n[old](./AGENTS.md)\n```\n\n[real](./AGENTS.md)", true)>]
    [<TestCase("src/Grace.Server/README.md", "[old]: ./AGENTS&#46;md", true)>]
    [<TestCase("src/Grace.Server/README.md", "[literal]: ./AGENTS&amp;#46;md", false)>]
    member _.DeletedGuideReferencesResolveRelativeTargets(document: string, line: string, expected: bool) =
        Assert.That(referencesDeletedGuide (Path.Combine(repoRoot, document)) line, Is.EqualTo expected)

    /// Enforces that pruned coding-agent instruction guides remain deleted and no tracked Markdown or TOML file links to them.
    [<Test>]
    member _.TrackedDocsDoNotReferenceDeletedAgentGuides() =
        let nestedAgentGuides =
            Directory.EnumerateFiles(srcRoot, "AGENTS.md", SearchOption.AllDirectories)
            |> Seq.filter (fun path -> not (isBuildArtifactPath path))
            |> Seq.map relativePath
            |> Seq.toArray

        Assert.That(
            nestedAgentGuides,
            Is.Empty,
            $"""Nested AGENTS.md files under src/ were pruned per ablation results:{Environment.NewLine}{String.Join(Environment.NewLine, nestedAgentGuides)}"""
        )

        let skillRoot = Path.Combine(repoRoot, "skills", "grace")

        let remainingSkillFiles =
            if Directory.Exists(skillRoot) then
                Directory.EnumerateFiles(skillRoot, "*", SearchOption.AllDirectories)
                |> Seq.map relativePath
                |> Seq.toArray
            else
                Array.empty

        Assert.That(
            remainingSkillFiles,
            Is.Empty,
            $"""skills/grace files were pruned per ablation results:{Environment.NewLine}{String.Join(Environment.NewLine, remainingSkillFiles)}"""
        )

        let docFiles =
            let startInfo = System.Diagnostics.ProcessStartInfo("git")
            startInfo.WorkingDirectory <- repoRoot
            startInfo.UseShellExecute <- false
            startInfo.CreateNoWindow <- true
            startInfo.RedirectStandardOutput <- true
            startInfo.RedirectStandardError <- true
            startInfo.StandardOutputEncoding <- Encoding.UTF8
            startInfo.ArgumentList.Add("ls-files")
            startInfo.ArgumentList.Add("-z")
            use git = new System.Diagnostics.Process(StartInfo = startInfo)
            Assert.That(git.Start(), Is.True, "Could not list tracked repository files.")
            let output = git.StandardOutput.ReadToEndAsync()
            let error = git.StandardError.ReadToEndAsync()

            if not (git.WaitForExit(30_000)) then
                git.Kill(true)
                failwith "Listing tracked repository files timed out."

            Assert.That(git.ExitCode, Is.EqualTo 0, error.GetAwaiter().GetResult())

            output
                .GetAwaiter()
                .GetResult()
                .Split('\u0000', StringSplitOptions.RemoveEmptyEntries)
            |> Array.filter (fun path ->
                path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".toml", StringComparison.OrdinalIgnoreCase))
            |> Array.map (fun path -> Path.Combine(repoRoot, path))

        let staleReferences =
            [
                for path in docFiles do
                    let content = File.ReadAllText(path)

                    if referencesDeletedGuide path content then
                        yield $"{relativePath path}: references a deleted coding-agent guide"
            ]

        Assert.That(
            staleReferences,
            Is.Empty,
            $"""Tracked docs and configs must not reference deleted agent guides:{Environment.NewLine}{String.Join(Environment.NewLine, staleReferences)}"""
        )
