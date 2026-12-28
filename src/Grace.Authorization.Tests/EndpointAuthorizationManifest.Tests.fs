namespace Grace.Authorization.Tests

open Grace.Server.Security.EndpointAuthorizationManifest
open Grace.Types.Authorization
open NUnit.Framework
open System
open System.IO
open System.Text.RegularExpressions
open System.Threading.Tasks

/// Reads F# source text for the tests that compare Startup.Server.fs with the endpoint authorization manifest.
module StartupSource =

    /// Removes F# comments from source text: nested (* *) block comments by depth, and // line comments, while keeping
    /// string literals (including "https://..." and triple-quoted strings) intact. Newlines are kept so layout survives.
    let stripComments (text: string) =
        let result = Text.StringBuilder(text.Length)
        let mutable index = 0
        let mutable blockDepth = 0

        let startsWithAt (token: string) position =
            position + token.Length <= text.Length
            && String.CompareOrdinal(text, position, token, 0, token.Length) = 0

        while index < text.Length do
            if blockDepth > 0 then
                if startsWithAt "(*" index then
                    blockDepth <- blockDepth + 1
                    index <- index + 2
                elif startsWithAt "*)" index then
                    blockDepth <- blockDepth - 1
                    index <- index + 2
                else
                    if text[index] = '\n' then result.Append('\n') |> ignore
                    index <- index + 1
            elif startsWithAt "\"\"\"" index then
                let closing = text.IndexOf("\"\"\"", index + 3, StringComparison.Ordinal)
                let stop = if closing < 0 then text.Length else closing + 3
                result.Append(text, index, stop - index) |> ignore
                index <- stop
            elif text[index] = '"' then
                let start = index
                index <- index + 1

                while index < text.Length && text[index] <> '"' do
                    if text[index] = '\\' then index <- index + 1
                    index <- index + 1

                index <- min text.Length (index + 1)

                result.Append(text, start, index - start)
                |> ignore
            elif startsWithAt "(*)" index then
                // The multiplication operator section, not a comment.
                result.Append("(*)") |> ignore
                index <- index + 3
            elif startsWithAt "(*" index then
                blockDepth <- 1
                index <- index + 2
            elif startsWithAt "//" index then
                while index < text.Length && text[index] <> '\n' do
                    index <- index + 1
            else
                result.Append(text[index]) |> ignore
                index <- index + 1

        result.ToString()

    /// The path of Startup.Server.fs.
    let startupPath = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", "Startup.Server.fs"))

    /// Lexes F# source the way the compiler separates code, comments, and literals. Returns three things:
    /// - the source with every comment blanked out (same length, line breaks kept), so commented-out code never reads as
    ///   active;
    /// - a code view of the same length that also masks every literal and double-backtick identifier, so a pattern can
    ///   only ever match code (each string literal's first character becomes \u0002, everything else masked \u0001);
    /// - the [start, end) span of every string literal in code.
    /// It tracks nested `(* *)` comments; `//` comments, which end at CR, LF, or CRLF; double-backtick identifiers; the
    /// `(*)` operator; and string and char literals: regular with escapes, verbatim `@"..."`, triple-quoted, and their
    /// `$` interpolated forms, whose holes are lexed as code with their own comments, literals, and braces. Inside a
    /// block comment, char and string literals and `(*)` are read as the compiler reads them. An unterminated literal,
    /// identifier, hole, or comment fails loudly.
    let tokenizeSource (text: string) =
        let charLiteral = Regex("\\G'(?:\\\\(?:u[0-9a-fA-F]{4}|U[0-9a-fA-F]{8}|[0-9]{3}|[^\\r\\n])|[^\\\\'\\r\\n])'")

        let at (index: int) (token: string) =
            index + token.Length <= text.Length
            && String.CompareOrdinal(text, index, token, 0, token.Length) = 0

        /// The index of the first CR or LF at or after `index`, or the end of the text.
        let lineEnd (index: int) =
            let found = text.IndexOfAny([| '\r'; '\n' |], index)
            if found < 0 then text.Length else found

        /// The index just past the double-backtick identifier that starts at `index`.
        let backtickEnd (index: int) =
            let close = text.IndexOf("``", index + 2, StringComparison.Ordinal)

            if close < 0 || close + 2 > lineEnd index then
                invalidOp $"Unterminated double-backtick identifier at offset {index}."

            close + 2

        /// The index just past the literal that starts at `index`, or None when none starts there. Inside a block
        /// comment the compiler reads `$` as plain text, so `interpolation` is false there.
        let rec literalEnd (index: int) (interpolation: bool) : int option =
            if text[index] = '\'' then
                let character = charLiteral.Match(text, index)

                if character.Success then Some(index + character.Length) else None
            else
                let mutable start = index
                let mutable dollars = 0
                let mutable verbatim = false

                while start < text.Length
                      && (text[start] = '$' || text[start] = '@') do
                    if text[start] = '@' then verbatim <- true else dollars <- dollars + 1

                    start <- start + 1

                if start >= text.Length
                   || text[start] <> '"'
                   || (dollars > 0 && not interpolation) then
                    None
                else
                    // In a verbatim string `""` is an escaped quote, so `@"""` opens a verbatim string, not a triple one.
                    let triple = not verbatim && at start "\"\"\""
                    let mutable position = if triple then start + 3 else start + 1
                    let mutable finish = None

                    while finish.IsNone do
                        if position >= text.Length then
                            invalidOp $"Unterminated string at offset {index}."

                        if triple && at position "\"\"\"" then
                            // A triple-quoted string can end in more than three quotes; the last three close it.
                            let mutable close = position + 3

                            while close < text.Length && text[close] = '"' do
                                close <- close + 1

                            finish <- Some close
                        elif not triple && text[position] = '"' then
                            if verbatim
                               && position + 1 < text.Length
                               && text[position + 1] = '"' then
                                position <- position + 2
                            else
                                finish <- Some(position + 1)
                        elif not triple
                             && not verbatim
                             && text[position] = '\\' then
                            position <- position + 2
                        elif dollars > 0 && text[position] = '{' then
                            let mutable run = 0

                            while position + run < text.Length
                                  && text[position + run] = '{' do
                                run <- run + 1

                            // With one `$`, `{{` is a literal brace and an odd run opens a hole after its pairs. With
                            // more, a run of at least that many braces opens a hole; a shorter run is literal.
                            let opensHole = if dollars = 1 then run % 2 = 1 else run >= dollars

                            position <- if opensHole then holeEnd (position + run) dollars else position + run
                        else
                            position <- position + 1

                    finish

        /// The index just past the interpolation hole whose code starts at `index`, closed by `braces` braces.
        and holeEnd (index: int) (braces: int) : int =
            let mutable position = index
            let mutable depth = 0
            let mutable finish = None

            while finish.IsNone do
                if position >= text.Length then
                    invalidOp $"Unterminated interpolation hole at offset {index}."

                if at position "``" then
                    position <- backtickEnd position
                elif at position "(*)" then
                    position <- position + 3
                elif at position "(*" then
                    position <- blockCommentEnd position
                elif at position "//" then
                    position <- lineEnd position
                else
                    match literalEnd position true with
                    | Some literalFinish -> position <- literalFinish
                    | None ->
                        match text[position] with
                        | '{' ->
                            depth <- depth + 1
                            position <- position + 1
                        | '}' when depth > 0 ->
                            depth <- depth - 1
                            position <- position + 1
                        | '}' -> finish <- Some(position + braces)
                        | _ -> position <- position + 1

            finish.Value

        /// The index just past the block comment that opens at `index`, nested comments included.
        and blockCommentEnd (index: int) : int =
            let mutable position = index + 2
            let mutable depth = 1

            while depth > 0 do
                if position >= text.Length then invalidOp "Unterminated block comment."

                if at position "(*)" then
                    position <- position + 3
                else
                    match literalEnd position false with
                    | Some literalFinish -> position <- literalFinish
                    | None when at position "(*" ->
                        depth <- depth + 1
                        position <- position + 2
                    | None when at position "*)" ->
                        depth <- depth - 1
                        position <- position + 2
                    | None -> position <- position + 1

            position

        let active = Text.StringBuilder(text.Length)
        let code = Text.StringBuilder(text.Length)
        let stringSpans = ResizeArray<int * int>()

        /// Writes text[from..until) unchanged to both views.
        let emitCode (from: int) (until: int) =
            active.Append(text, from, until - from) |> ignore
            code.Append(text, from, until - from) |> ignore

        /// Writes text[from..until) as spaces to both views, keeping line breaks.
        let emitComment (from: int) (until: int) =
            for position in from .. until - 1 do
                let character = text[position]

                let blank = if character = '\n' || character = '\r' then character else ' '

                active.Append(blank) |> ignore
                code.Append(blank) |> ignore

        /// Writes text[from..until) unchanged to the comment-blanked view and masked to the code view.
        let emitMasked (from: int) (until: int) (isString: bool) =
            active.Append(text, from, until - from) |> ignore

            for position in from .. until - 1 do
                code.Append(if isString && position = from then '\u0002' else '\u0001')
                |> ignore

            if isString then stringSpans.Add((from, until))

        let mutable index = 0

        while index < text.Length do
            if at index "``" then
                let finish = backtickEnd index
                emitMasked index finish false
                index <- finish
            elif at index "(*)" then
                // The multiplication operator, not a comment.
                emitCode index (index + 3)
                index <- index + 3
            elif at index "(*" then
                let finish = blockCommentEnd index
                emitComment index finish
                index <- finish
            elif at index "//" then
                let finish = lineEnd index
                emitComment index finish
                index <- finish
            else
                match literalEnd index true with
                | Some finish ->
                    emitMasked index finish (text[index] <> '\'')
                    index <- finish
                | None ->
                    emitCode index (index + 1)
                    index <- index + 1

        active.ToString(), code.ToString(), stringSpans.ToArray()

    /// Matches a method block, or a `route`, `routef`, or `subRoute` and its path, in the tokenizer's code view. A string
    /// literal there is \u0002 followed by \u0001 for each remaining character.
    let tokenRegex = Regex("(?<method>\\bGET\\b|\\bPOST\\b|\\bPUT\\b)\\s*\\[|(?<![\\w'])(?<kind>subRoute|routef|route)\\s*(?<path>\u0002\u0001*)")

    /// Parses the route registrations in the endpoints table of `source` as (method, full path, handler expression,
    /// metadata). Only code counts: comments are blank and literals are masked, in the handler and metadata too. The
    /// handler expression is the whitespace-normalized text after the route's path, up to its `|>` metadata or the next
    /// route token, so it reads the same whether the registration spans one line or several. The metadata is the text
    /// from that `|>` on.
    let parseStartupRouteRegistrationsIn (source: string) =
        let _, code, _ = tokenizeSource source

        // The table runs from its opening bracket to the matching one. Brackets in comments and literals are already masked.
        let table = Regex.Match(code, "\\blet endpoints\\s*=\\s*\\[(?>[^\\[\\]]+|\\[(?<depth>)|\\](?<-depth>))*(?(depth)(?!))\\]")

        if not table.Success then
            invalidOp "The source has no complete endpoints table."

        // Only the text after the table is dropped, so an offset here is the same offset in `source`.
        let text = code.Substring(0, table.Index + table.Length)

        let matches =
            tokenRegex.Matches(text, table.Index)
            |> Seq.toArray

        /// Tracks current Prefix changes so this scenario can assert the resulting side effect explicitly.
        let mutable currentPrefix = String.Empty
        /// Tracks current Method changes so this scenario can assert the resulting side effect explicitly.
        let mutable currentMethod = String.Empty
        let routes = ResizeArray<string * string * string * string>()

        for matchIndex in 0 .. matches.Length - 1 do
            let matchItem = matches[matchIndex]

            if matchItem.Groups["method"].Success then
                currentMethod <- matchItem.Groups["method"].Value
            elif matchItem.Groups["kind"].Success then
                let kind = matchItem.Groups["kind"].Value
                // The path is masked in the code view, so read it, without its quotes, from the source.
                let path = source.Substring(matchItem.Groups["path"].Index + 1, matchItem.Groups["path"].Length - 2)

                if kind = "subRoute" then
                    currentPrefix <- path
                else if String.IsNullOrWhiteSpace currentMethod then
                    invalidOp $"Missing HTTP method before route '{path}'."
                else
                    let fullPath =
                        if String.IsNullOrWhiteSpace currentPrefix then
                            path
                        else
                            $"{currentPrefix}{path}"

                    let handlerStart = matchItem.Index + matchItem.Length

                    let handlerEnd =
                        if matchIndex + 1 < matches.Length then
                            matches[matchIndex + 1].Index
                        else
                            text.Length

                    let handlerText = text.Substring(handlerStart, handlerEnd - handlerStart)
                    let metadataStart = handlerText.IndexOf("|>", StringComparison.Ordinal)

                    let metadata =
                        if metadataStart >= 0 then
                            handlerText.Substring(metadataStart)
                        else
                            String.Empty

                    let handler =
                        (if metadataStart >= 0 then
                             handlerText.Substring(0, metadataStart)
                         else
                             handlerText)
                            .Trim([| ' '; '\t'; '\r'; '\n'; '['; ']' |])
                        // Collapse whitespace, then drop it just inside parentheses, so layout never changes the text.
                        |> fun expression -> Regex.Replace(expression, "\\s+", " ")
                        |> fun expression -> Regex.Replace(expression, "\\( | \\)", (fun (m: Match) -> m.Value.Trim()))

                    routes.Add(currentMethod, fullPath, handler, metadata)

        routes |> Seq.toList

    /// Every active registration in the endpoints table of Startup.Server.fs.
    let parseStartupRouteRegistrations () = parseStartupRouteRegistrationsIn (File.ReadAllText(startupPath))

/// Contains tests covering endpoint authorization manifest behavior.
[<Parallelizable(ParallelScope.All)>]
type EndpointAuthorizationManifestTests() =

    let startupPath = StartupSource.startupPath

    /// Parses startup routes.
    let parseStartupRoutes () =
        StartupSource.parseStartupRouteRegistrations ()
        |> List.map (fun (method_, path, _, _) -> method_, path)
        |> List.append [ ("GET", "/metrics")
                         ("GET", "/notifications") ]

    /// Asserts route security.
    let assertRouteSecurity method_ path (expectedSecurity: EndpointSecurity) =
        let matchingDefinitions =
            definitions
            |> List.filter (fun definition ->
                definition.Method = method_
                && definition.Path = path)

        match matchingDefinitions with
        | [ definition ] ->
            Assert.That(
                definition.Security,
                Is.EqualTo(expectedSecurity),
                $"Expected {method_} {path} to use {expectedSecurity}, but manifest uses {definition.Security}."
            )
        | [] -> Assert.Fail($"Expected EndpointAuthorizationManifest to include {method_} {path}.")
        | _ -> Assert.Fail($"Expected EndpointAuthorizationManifest to include one entry for {method_} {path}.")

    /// Asserts routes use security.
    let assertRoutesUseSecurity expectedSecurity routes =
        for method_, path in routes do
            assertRouteSecurity method_ path expectedSecurity

    /// Exercises includes security coverage for the authorization endpoint Authorization Manifest contract.
    let rec includesSecurity expectedSecurity actualSecurity =
        actualSecurity = expectedSecurity
        || match actualSecurity with
           | AnyOf requirements
           | AllOf requirements ->
               requirements
               |> List.exists (includesSecurity expectedSecurity)
           | _ -> false

    /// Asserts route requires security.
    let assertRouteRequiresSecurity method_ path (expectedSecurity: EndpointSecurity) =
        let matchingDefinitions =
            definitions
            |> List.filter (fun definition ->
                definition.Method = method_
                && definition.Path = path)

        match matchingDefinitions with
        | [ definition ] ->
            Assert.That(
                includesSecurity expectedSecurity definition.Security,
                Is.True,
                $"Expected {method_} {path} to require {expectedSecurity}, but manifest uses {definition.Security}."
            )
        | [] -> Assert.Fail($"Expected EndpointAuthorizationManifest to include {method_} {path}.")
        | _ -> Assert.Fail($"Expected EndpointAuthorizationManifest to include one entry for {method_} {path}.")

    /// Asserts route does not require security.
    let assertRouteDoesNotRequireSecurity method_ path (unexpectedSecurity: EndpointSecurity) =
        let matchingDefinitions =
            definitions
            |> List.filter (fun definition ->
                definition.Method = method_
                && definition.Path = path)

        match matchingDefinitions with
        | [ definition ] ->
            Assert.That(
                includesSecurity unexpectedSecurity definition.Security,
                Is.False,
                $"Expected {method_} {path} not to require {unexpectedSecurity}, but manifest uses {definition.Security}."
            )
        | [] -> Assert.Fail($"Expected EndpointAuthorizationManifest to include {method_} {path}.")
        | _ -> Assert.Fail($"Expected EndpointAuthorizationManifest to include one entry for {method_} {path}.")

    /// Exercises write or admin coverage for the authorization endpoint Authorization Manifest contract.
    let writeOrAdmin adminOperation writeOperation resourceKind =
        AnyOf [ Authorized(adminOperation, resourceKind)
                Authorized(writeOperation, resourceKind) ]

    /// Exercises operations in security coverage for the authorization endpoint Authorization Manifest contract.
    let rec operationsInSecurity security =
        match security with
        | Authorized (operation, _) -> [ operation ]
        | AnyOf requirements
        | AllOf requirements -> requirements |> List.collect operationsInSecurity
        | AllowAnonymous
        | Authenticated -> []

    /// Asserts route uses canonical operation names.
    let assertRouteUsesCanonicalOperationNames method_ path (expectedOperationNames: string list) =
        let matchingDefinitions =
            definitions
            |> List.filter (fun definition ->
                definition.Method = method_
                && definition.Path = path)

        match matchingDefinitions with
        | [ definition ] ->
            let actualOperationNames =
                definition.Security
                |> operationsInSecurity
                |> List.map string
                |> List.toArray

            Assert.That(actualOperationNames, Is.EquivalentTo(expectedOperationNames), $"{method_} {path} must use canonical full operation names.")

            let abbreviatedNames =
                actualOperationNames
                |> Array.filter (fun operationName ->
                    [
                        "OrgAdmin"
                        "OrgWrite"
                        "RepoAdmin"
                        "RepoWrite"
                    ]
                    |> List.contains operationName)

            Assert.That(abbreviatedNames, Is.Empty, $"{method_} {path} must not use stale abbreviated operation names.")
        | [] -> Assert.Fail($"Expected EndpointAuthorizationManifest to include {method_} {path}.")
        | _ -> Assert.Fail($"Expected EndpointAuthorizationManifest to include one entry for {method_} {path}.")

    /// Reads the manifest entry for one route.
    let manifestSecurity method_ path =
        definitions
        |> List.find (fun definition ->
            definition.Method = method_
            && definition.Path = path)
        |> fun definition -> definition.Security

    /// Parses an `Operation` case name as written in Startup.Server.fs.
    let parseOperation (name: string) =
        let unionCase =
            Microsoft.FSharp.Reflection.FSharpType.GetUnionCases(typeof<Operation>)
            |> Array.find (fun case -> case.Name = name)

        Microsoft.FSharp.Reflection.FSharpValue.MakeUnion(unionCase, [||]) :?> Operation

    /// F# source with its comments blanked out.
    let blankComments (text: string) =
        let active, _, _ = StartupSource.tokenizeSource text
        active

    /// The Branch guards Startup.Server.fs defines: guard name to the middleware helper it calls and the operations it
    /// checks, in order. A guard may run the hidden-Branch check (Issue #1251) before its permission check.
    let parseBranchGuards () =
        let _, code, _ = StartupSource.tokenizeSource (File.ReadAllText(startupPath))

        Regex.Matches(
            code,
            "\\blet\\s+(?<name>require\\w+)\\s*:\\s*HttpHandler\\s*=\\s*(?:composeHandlers\\s+Branch\\.HiddenBranchCommandAsMissing\\s+\\(\\s*)?AuthorizationMiddleware\\.(?<helper>requiresPermission|requiresAnyPermission)\\s+(?:Operation\\.(?<op>\\w+)|\\[(?<ops>[^\\]]*)\\])\\s+branchResourceFromContext\\b"
        )
        |> Seq.map (fun guard ->
            let operations =
                if guard.Groups["op"].Success then
                    [
                        parseOperation guard.Groups["op"].Value
                    ]
                else
                    Regex.Matches(guard.Groups["ops"].Value, "Operation\\.(\\w+)")
                    |> Seq.map (fun operation -> parseOperation operation.Groups[1].Value)
                    |> Seq.toList

            guard.Groups["name"].Value, (guard.Groups["helper"].Value, operations))
        |> Map.ofSeq

    /// The security a Branch guard enforces, written as a manifest entry.
    let branchGuardSecurity (helper: string, operations: Operation list) =
        match helper, operations with
        | "requiresPermission", [ operation ] -> Authorized(operation, ResourceKind.Branch)
        | _ ->
            operations
            |> List.map (fun operation -> Authorized(operation, ResourceKind.Branch))
            |> AnyOf

    /// The value the compiler gives the content of a regular `"..."` string literal: the simple escapes, `\DDD`
    /// trigraphs, `\xHH`, `\u` with four hex digits, `\U` with eight, and a backslash-newline continuation, which also
    /// drops the next line's leading blanks. Any other backslash stays as written.
    let decodeStringContent (content: string) =
        let value = Text.StringBuilder(content.Length)

        let digitsAt (start: int) (count: int) (isDigit: char -> bool) =
            start + count <= content.Length
            && Seq.forall isDigit (content.Substring(start, count))

        let mutable index = 0

        while index < content.Length do
            if content[index] <> '\\'
               || index + 1 >= content.Length then
                value.Append(content[index]) |> ignore
                index <- index + 1
            else
                let escaped (character: char) (length: int) =
                    value.Append(character) |> ignore
                    index <- index + length

                match content[index + 1] with
                | digit when
                    Char.IsAsciiDigit digit
                    && digitsAt (index + 1) 3 Char.IsAsciiDigit
                    ->
                    escaped (char (int (content.Substring(index + 1, 3)))) 4
                | 'n' -> escaped '\n' 2
                | 't' -> escaped '\t' 2
                | 'b' -> escaped '\b' 2
                | 'r' -> escaped '\r' 2
                | 'a' -> escaped '\a' 2
                | 'f' -> escaped '\f' 2
                | 'v' -> escaped '\v' 2
                | '\\' -> escaped '\\' 2
                | '"' -> escaped '"' 2
                | '\'' -> escaped '\'' 2
                | '0' -> escaped (char 0) 2
                | 'x' when digitsAt (index + 2) 2 Char.IsAsciiHexDigit -> escaped (char (Convert.ToInt32(content.Substring(index + 2, 2), 16))) 4
                | 'u' when digitsAt (index + 2) 4 Char.IsAsciiHexDigit -> escaped (char (Convert.ToInt32(content.Substring(index + 2, 4), 16))) 6
                | 'U' when digitsAt (index + 2) 8 Char.IsAsciiHexDigit ->
                    value.Append(Char.ConvertFromUtf32(Convert.ToInt32(content.Substring(index + 2, 8), 16)))
                    |> ignore

                    index <- index + 10
                | '\r'
                | '\n' ->
                    index <-
                        index
                        + (if content[index + 1] = '\r'
                              && index + 2 < content.Length
                              && content[index + 2] = '\n' then
                               3
                           else
                               2)

                    while index < content.Length
                          && (content[index] = ' ' || content[index] = '\t') do
                        index <- index + 1
                | _ ->
                    value.Append('\\') |> ignore
                    index <- index + 1

        value.ToString()

    /// Every active `/branch` registration in `source`, by path. Each `route "<path>"` in code counts, whatever handler
    /// follows it; text inside a literal or a comment never counts, and the path is the string's compiled value. Each
    /// registration reads as Ok (Some guard) for `(composeHandlers guard Branch.X)`, Ok None for a bare `Branch.X` or
    /// `(Branch.X)`, or Error with the handler text when it has another form. A path registered twice keeps both entries.
    /// Limits: this reads source text, not the compiled program. `#if` branches aren't evaluated, so code in every
    /// branch counts, and a path must be a plain `"..."` string literal; any other path expression isn't read as a
    /// registration, so a checked route written that way fails as unregistered.
    let parseBranchRouteGuardsIn (source: string) =
        let active, code, stringSpans = StartupSource.tokenizeSource source

        /// The span and content of the plain `"..."` string literal that starts at `index`, if one does.
        let plainStringAt (index: int) =
            stringSpans
            |> Array.tryFind (fun (start, _) -> start = index)
            |> Option.bind (fun (start, finish) ->
                let literal = source.Substring(start, finish - start)

                if
                    literal.StartsWith("\"", StringComparison.Ordinal)
                    && not (literal.StartsWith("\"\"\"", StringComparison.Ordinal))
                then
                    Some(finish, decodeStringContent (literal.Substring(1, literal.Length - 2)))
                else
                    None)

        /// Code positions where `keyword` is followed by a plain string literal: the keyword's index, the literal's end,
        /// and its content.
        let keywordWithString (keyword: string) =
            Regex.Matches(code, $"(?<![\\w']){keyword}\\s*(?=\u0002)")
            |> Seq.choose (fun candidate ->
                plainStringAt (candidate.Index + candidate.Length)
                |> Option.map (fun (finish, content) -> candidate.Index, finish, content))
            |> Seq.toList

        let subRoutes = keywordWithString "subRoute"

        let blockStart =
            match subRoutes
                  |> List.tryFind (fun (_, _, content) -> content = "/branch")
                with
            | Some (start, _, _) -> start
            | None -> invalidOp "The source has no active /branch subRoute."

        let blockEnd =
            subRoutes
            |> List.tryFind (fun (start, _, _) -> start > blockStart)
            |> Option.map (fun (start, _, _) -> start)
            |> Option.defaultValue code.Length

        let guarded = Regex("\\G\\s+\\(composeHandlers\\s+(?<guard>\\w+)\\s+Branch\\.\\w+\\s*\\)")

        let bare = Regex("\\G\\s+(?:Branch\\.\\w+|\\(\\s*Branch\\.\\w+\\s*\\))")

        keywordWithString "route"
        |> List.filter (fun (start, _, _) -> start > blockStart && start < blockEnd)
        |> List.map (fun (_, handlerStart, path) ->
            let guardedHandler = guarded.Match(code, handlerStart)

            let handler =
                if guardedHandler.Success then
                    Ok(Some guardedHandler.Groups["guard"].Value)
                elif bare.Match(code, handlerStart).Success then
                    Ok None
                else
                    let handlerLength = min 80 (active.Length - handlerStart)

                    Error(
                        active
                            .Substring(handlerStart, handlerLength)
                            .Trim()
                    )

            $"/branch{path}", handler)
        |> List.groupBy fst
        |> List.map (fun (path, registrations) -> path, registrations |> List.map snd)
        |> Map.ofList

    /// Every active `/branch` registration in Startup.Server.fs, by path.
    let parseBranchRouteGuards () = parseBranchRouteGuardsIn (File.ReadAllText(startupPath))

    /// The guard of the one active registration of `path`, or a description of why there isn't exactly one that this
    /// check can read.
    let singleBranchRouteGuard (registrations: Map<string, Result<string option, string> list>) path =
        match registrations |> Map.tryFind path with
        | None
        | Some [] -> Error $"Startup.Server.fs has no active registration of POST {path}."
        | Some [ Ok guard ] -> Ok guard
        | Some [ Error handler ] -> Error $"POST {path} is registered with a handler this check does not read: {handler}"
        | Some handlers -> Error $"Startup.Server.fs registers POST {path} {handlers.Length} times; it must register it once."

    /// The eleven Branch command routes #1242 guards.
    let branchCommandRoutes =
        [
            "/branch/delete"
            "/branch/enableAssign"
            "/branch/enableAutoRebase"
            "/branch/enableCheckpoint"
            "/branch/enableExternal"
            "/branch/enablePromotion"
            "/branch/enableSave"
            "/branch/enableTag"
            "/branch/setPromotionMode"
            "/branch/updateParentBranch"
            "/branch/rebase"
        ]

    /// Verifies that manifest covers all routes.
    [<Test>]
    member _.ManifestCoversAllRoutes() =
        let startupRoutes = parseStartupRoutes () |> Set.ofList

        let manifestRoutes =
            definitions
            |> List.map (fun definition -> definition.Method, definition.Path)
            |> Set.ofList

        let missing = startupRoutes - manifestRoutes

        if missing.Count > 0 then
            let missingText =
                missing
                |> Seq.sort
                |> Seq.map (fun (method, path) -> $"{method} {path}")
                |> String.concat Environment.NewLine

            Assert.Fail($"EndpointAuthorizationManifest is missing routes:{Environment.NewLine}{missingText}")

        let extra = manifestRoutes - startupRoutes

        if extra.Count > 0 then
            let extraText =
                extra
                |> Seq.sort
                |> Seq.map (fun (method, path) -> $"{method} {path}")
                |> String.concat Environment.NewLine

            Assert.Fail($"EndpointAuthorizationManifest includes routes not in Startup.Server.fs:{Environment.NewLine}{extraText}")

    /// Verifies that manifest does not contain duplicates.
    [<Test>]
    member _.ManifestDoesNotContainDuplicates() =
        let duplicates =
            definitions
            |> List.groupBy (fun definition -> definition.Method, definition.Path)
            |> List.choose (fun (key, entries) -> if entries.Length > 1 then Some key else None)

        if duplicates.Length > 0 then
            let message =
                duplicates
                |> List.map (fun (method, path) -> $"{method} {path}")
                |> String.concat Environment.NewLine

            Assert.Fail($"EndpointAuthorizationManifest contains duplicate entries:{Environment.NewLine}{message}")

    /// Verifies the catalog is readable with repository read, catalog changes stay repository-admin, and Library content
    /// operations use the specialized Library roles.
    [<Test>]
    member _.LibraryContentRoutesUseAcceptedRepositoryPolicies() =
        // Every working copy needs the Library roots to keep Library files out of version control, including copies
        // whose users have no Library role, so reading the catalog needs only repository read.
        assertRouteSecurity "POST" "/libraries/catalog/get" (Authorized(Operation.RepositoryRead, ResourceKind.Repository))

        [
            "POST", "/libraries/list"
            "POST", "/libraries/bootstrap/start"
            "POST", "/libraries/bootstrap/continue"
            "POST", "/libraries/changes/get"
            "POST", "/libraries/content/read"
            "POST", "/libraries/status/get"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.LibraryRead, ResourceKind.Repository))

        [
            "POST", "/libraries/changes/submit"
            "POST", "/libraries/content/prepare"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.LibraryWrite, ResourceKind.Repository))

        [
            "POST", "/libraries/add"
            "POST", "/libraries/remove"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.RepositoryAdmin, ResourceKind.Repository))

        assertRouteSecurity "GET" "/libraries/content/%s" AllowAnonymous

    /// Verifies that approval policy routes require repository policy manage.
    [<Test>]
    member _.ApprovalPolicyRoutesRequireRepositoryPolicyManage() =
        [
            "POST", "/approval/policy/create"
            "POST", "/approval/policy/list"
            "POST", "/approval/policy/show"
            "POST", "/approval/policy/update"
            "POST", "/approval/policy/enable"
            "POST", "/approval/policy/disable"
            "POST", "/approval/policy/delete"
            "POST", "/approval/policy/evaluate"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.ApprovalPolicyManage, ResourceKind.Repository))

    /// Verifies that approval request routes use expected repository policies.
    [<Test>]
    member _.ApprovalRequestRoutesUseExpectedRepositoryPolicies() =
        [
            "POST", "/approval/request/list"
            "POST", "/approval/request/show"
            "POST", "/approval/request/history"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.ApprovalRequestRead, ResourceKind.Repository))

        [
            "POST", "/approval/request/approve"
            "POST", "/approval/request/reject"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.ApprovalRequestRespond, ResourceKind.Repository))

        assertRouteSecurity "POST" "/approval/request/_seedGenerated" Authenticated

    /// Verifies that webhook routes use expected repository policies.
    [<Test>]
    member _.WebhookRoutesUseExpectedRepositoryPolicies() =
        [
            "POST", "/webhook/rule/create"
            "POST", "/webhook/rule/list"
            "POST", "/webhook/rule/show"
            "POST", "/webhook/rule/update"
            "POST", "/webhook/rule/enable"
            "POST", "/webhook/rule/disable"
            "POST", "/webhook/rule/delete"
            "POST", "/webhook/rule/test"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.WebhookManage, ResourceKind.Repository))

        [
            "POST", "/webhook/delivery/list"
            "POST", "/webhook/delivery/show"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.WebhookDeliveryRead, ResourceKind.Repository))

    /// Verifies that storage routes use expected path and repository policies.
    [<Test>]
    member _.StorageRoutesUseExpectedPathAndRepositoryPolicies() =
        [
            "POST", "/storage/getDownloadUri"
            "POST", "/storage/getContentBlockDownloadUri"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.PathRead, ResourceKind.Path))

        [
            "POST", "/storage/discoverContentBlocks"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.RepositoryRead, ResourceKind.Repository))

        [
            "POST", "/storage/claimReuseRanges"
            "POST", "/storage/confirmContentBlockUpload"
            "POST", "/storage/finalizeManifestUpload"
            "POST", "/storage/getContentBlockUploadUri"
            "POST", "/storage/getUploadMetadataForFiles"
            "POST", "/storage/getUploadUri"
            "POST", "/storage/issueDedupeDiscovery"
            "POST", "/storage/registerContentBlockUpload"
            "POST", "/storage/startManifestUploadSession"
        ]
        |> assertRoutesUseSecurity (
            AllOf [ Authorized(Operation.PathWrite, ResourceKind.Path)
                    AnyOf [ Authorized(Operation.PathWrite, ResourceKind.Repository)
                            AllOf [ Authorized(Operation.RepositoryRead, ResourceKind.Repository)
                                    Authorized(Operation.BranchWrite, ResourceKind.Branch) ] ] ]
        )

    /// Verifies RepositoryRead for the batch Reference lookup, all Diff routes and the DirectoryVersion reads in the
    /// manifest and Startup.
    [<TestCase("/repository/getReferencesByReferenceId", "Repository.GetReferencesByReferenceId")>]
    [<TestCase("/directory/get", "DirectoryVersion.Get")>]
    [<TestCase("/directory/getByDirectoryIds", "DirectoryVersion.GetByDirectoryIds")>]
    [<TestCase("/directory/getBySha256Hash", "DirectoryVersion.GetBySha256Hash")>]
    [<TestCase("/directory/getByBlake3Hash", "DirectoryVersion.GetByBlake3Hash")>]
    [<TestCase("/directory/getDirectoryVersionsRecursive", "DirectoryVersion.GetDirectoryVersionsRecursive")>]
    [<TestCase("/diff/getDiff", "Diff.GetDiff")>]
    [<TestCase("/diff/getDiffBySha256Hash", "Diff.GetDiffBySha256Hash")>]
    [<TestCase("/diff/getDiffByBlake3Hash", "Diff.GetDiffByBlake3Hash")>]
    [<TestCase("/diff/populate", "Diff.Populate")>]
    member _.DiffAndBatchReferenceRoutesRequireRepositoryRead(path: string, handler: string) =
        assertRouteSecurity "POST" path (Authorized(Operation.RepositoryRead, ResourceKind.Repository))

        // Check every POST registration of this path across route groups and line breaks.
        let registeredHandlers =
            StartupSource.parseStartupRouteRegistrations ()
            |> List.filter (fun (method_, routePath, _, _) -> method_ = "POST" && routePath = path)
            |> List.map (fun (_, _, registeredHandler, _) -> registeredHandler)

        Assert.That(
            registeredHandlers,
            Is.EqualTo(
                [
                    $"(composeHandlers requireRepositoryRead {handler})"
                ]
            ),
            $"Startup.Server.fs must register POST {path} once, guarded with requireRepositoryRead."
        )

    /// Verifies that scope creation routes require parent write or admin operations.
    [<Test>]
    member _.ScopeCreationRoutesRequireParentWriteOrAdminOperations() =
        [
            "POST", "/owner/create", writeOrAdmin Operation.SystemAdmin Operation.SystemOperate ResourceKind.System
            "POST", "/organization/create", writeOrAdmin Operation.OwnerAdmin Operation.OwnerWrite ResourceKind.Owner
            "POST", "/repository/create", writeOrAdmin Operation.OrganizationAdmin Operation.OrganizationWrite ResourceKind.Organization
            "POST", "/branch/create", writeOrAdmin Operation.RepositoryAdmin Operation.RepositoryWrite ResourceKind.Repository
        ]
        |> List.iter (fun (method_, path, expectedSecurity) -> assertRouteSecurity method_ path expectedSecurity)

        assertRouteDoesNotRequireSecurity "POST" "/branch/create" (Authorized(Operation.BranchWrite, ResourceKind.Branch))

    /// Verifies that creation route operations use canonical full names.
    [<Test>]
    member _.CreationRouteOperationsUseCanonicalFullNames() =
        [
            "POST", "/owner/create", [ "SystemAdmin"; "SystemOperate" ]
            "POST", "/organization/create", [ "OwnerAdmin"; "OwnerWrite" ]
            "POST",
            "/repository/create",
            [
                "OrganizationAdmin"
                "OrganizationWrite"
            ]
            "POST", "/branch/create", [ "RepositoryAdmin"; "RepositoryWrite" ]
            "POST",
            "/directory/create",
            [
                "RepositoryRead"
                "BranchWrite"
                "PathWrite"
            ]
            "POST",
            "/directory/saveDirectoryVersions",
            [
                "RepositoryRead"
                "BranchWrite"
                "PathWrite"
            ]
        ]
        |> List.iter (fun (method_, path, expectedOperationNames) -> assertRouteUsesCanonicalOperationNames method_ path expectedOperationNames)

    /// Seven Reference creation routes accept BranchWrite or BranchAdmin. Rebase checks BranchWrite once below.
    [<Test>]
    member _.BranchReferenceCreationRoutesUseBranchWriteOrAdminNotRepositoryScopeCreation() =
        [
            "POST", "/branch/assign"
            "POST", "/branch/checkpoint"
            "POST", "/branch/commit"
            "POST", "/branch/createExternal"
            "POST", "/branch/promote"
            "POST", "/branch/revealReference"
            "POST", "/branch/save"
            "POST", "/branch/tag"
        ]
        |> assertRoutesUseSecurity (writeOrAdmin Operation.BranchAdmin Operation.BranchWrite ResourceKind.Branch)

        assertRouteDoesNotRequireSecurity "POST" "/branch/save" (Authorized(Operation.RepositoryWrite, ResourceKind.Repository))

    /// Verifies that deleting a branch and changing its settings or parent require BranchAdmin on that branch.
    [<Test>]
    member _.BranchDeleteAndSettingsRoutesRequireBranchAdmin() =
        Assert.Multiple(
            Action (fun () ->
                [
                    "POST", "/branch/delete"
                    "POST", "/branch/enableAssign"
                    "POST", "/branch/enableAutoRebase"
                    "POST", "/branch/enableCheckpoint"
                    "POST", "/branch/enableExternal"
                    "POST", "/branch/enablePromotion"
                    "POST", "/branch/enableSave"
                    "POST", "/branch/enableTag"
                    "POST", "/branch/setPromotionMode"
                    "POST", "/branch/updateParentBranch"
                ]
                |> assertRoutesUseSecurity (Authorized(Operation.BranchAdmin, ResourceKind.Branch)))
        )

    /// Verifies that rebase checks BranchWrite once. Every role that grants BranchAdmin also grants BranchWrite.
    [<Test>]
    member _.BranchRebaseRequiresOneBranchWriteCheck() = assertRouteSecurity "POST" "/branch/rebase" (Authorized(Operation.BranchWrite, ResourceKind.Branch))

    /// Verifies that each of the eleven Branch command routes registers, in Startup.Server.fs, a guard that enforces
    /// exactly its manifest entry. Removing or swapping a guard fails here even while the manifest stays right. It reads
    /// source text, so `#if` branches aren't evaluated and each path must be a plain `"..."` string literal.
    [<Test>]
    member _.BranchCommandRoutesRegisterTheGuardTheirManifestEntryNames() =
        let guards = parseBranchGuards ()
        let registrations = parseBranchRouteGuards ()

        Assert.Multiple(
            Action (fun () ->
                for path in branchCommandRoutes do
                    match singleBranchRouteGuard registrations path with
                    | Error problem -> Assert.Fail(problem)
                    | Ok None -> Assert.Fail($"POST {path} is registered with no permission guard.")
                    | Ok (Some guardName) ->
                        match guards |> Map.tryFind guardName with
                        | None -> Assert.Fail($"POST {path} uses {guardName}, which is not a Branch permission guard.")
                        | Some guard ->
                            let expected = manifestSecurity "POST" path

                            Assert.That(
                                branchGuardSecurity guard,
                                Is.EqualTo(expected),
                                $"POST {path} registers {guardName}, which does not enforce its manifest entry {expected}."
                            ))
        )

    /// Verifies that the comment blanking the route checks rely on handles nested block comments and F# literal forms,
    /// and fails on an unterminated comment or string.
    [<Test>]
    member _.CommentBlankingKeepsLiteralsAndBlanksNestedComments() =
        let source =
            [
                "let a = \"(* not a comment *)\" // line comment route \"/x\""
                "(* outer (* inner *) still comment route \"/y\" *)"
                "let b = @\"verbatim \"\"quoted\"\" // not a comment\""
                "let c = \"\"\"triple \"quoted\" (* not a comment *)\"\"\""
                "let d = '\"'"
                "let e = $\"interp {a} // kept\""
                "let f = (*) 2 3"
                "(* comment with \"string *) inside\" still comment *)"
                "let g = 'x'"
            ]
            |> String.concat "\n"

        let active = blankComments source

        Assert.Multiple(
            Action (fun () ->
                Assert.That(active.Length, Is.EqualTo(source.Length))

                for kept in
                    [
                        "let a = \"(* not a comment *)\""
                        "let b = @\"verbatim \"\"quoted\"\" // not a comment\""
                        "let c = \"\"\"triple \"quoted\" (* not a comment *)\"\"\""
                        "let d = '\"'"
                        "let e = $\"interp {a} // kept\""
                        "let f = (*) 2 3"
                        "let g = 'x'"
                    ] do
                    Assert.That(active, Does.Contain(kept))

                for blanked in
                    [
                        "line comment"
                        "route \"/x\""
                        "inner"
                        "still comment"
                        "route \"/y\""
                        "inside"
                    ] do
                    Assert.That(active, Does.Not.Contain(blanked)))
        )

        Assert.Throws<InvalidOperationException> (fun () ->
            blankComments "let a = 1 (* open (* nested *)"
            |> ignore)
        |> ignore

        Assert.Throws<InvalidOperationException>(fun () -> blankComments "let a = \"open" |> ignore)
        |> ignore

    /// Verifies that comment blanking reads a char literal or `(*)` inside a block comment, and a double-backtick
    /// identifier holding `(*` or `*)`, as the compiler does. The source is valid F#.
    [<Test>]
    member _.CommentBlankingReadsCharLiteralsOperatorsAndBacktickIdentifiersAsTheCompilerDoes() =
        let source =
            [
                "(* '\"' then \"a *) b\" still comment one *)"
                "(* multiply with (*) inside, still comment two *)"
                "let ``open (* paren`` = 1"
                "let ``close *) paren`` = 2"
                "let kept = ``open (* paren`` + ``close *) paren``"
            ]
            |> String.concat "\n"

        let active = blankComments source

        Assert.Multiple(
            Action (fun () ->
                Assert.That(active.Length, Is.EqualTo(source.Length))

                for kept in
                    [
                        "let ``open (* paren`` = 1"
                        "let ``close *) paren`` = 2"
                        "let kept = ``open (* paren`` + ``close *) paren``"
                    ] do
                    Assert.That(active, Does.Contain(kept))

                for blanked in
                    [
                        "still comment one"
                        "still comment two"
                    ] do
                    Assert.That(active, Does.Not.Contain(blanked)))
        )

    /// Verifies that route parsing counts `route` and `subRoute` only as code: text inside a string literal never
    /// counts, and a double-backtick identifier holding `(*` or `*)` doesn't hide a registration. The source is valid F#.
    [<Test>]
    member _.RouteParsingCountsOnlyCodeTokens() =
        let source =
            [
                "let note = \"\"\"subRoute \"/branch\" [ route \"/real\" (Branch.Real) ]\"\"\""
                "let ``open (* paren`` = 1"
                ""
                "let endpoints ="
                "    ["
                "        subRoute"
                "            \"/branch\""
                "            ["
                "                let sample = \"\"\"route \"/real\" (Branch.Real)\"\"\""
                "                POST [ route \"/real\" (composeHandlers requireBranchAdmin Branch.Real) ]"
                "            ]"
                "        subRoute \"/next\" []"
                "    ]"
                ""
                "let ``close *) paren`` = 2"
            ]
            |> String.concat "\n"

        let guard = singleBranchRouteGuard (parseBranchRouteGuardsIn source) "/branch/real"

        Assert.That(guard, Is.EqualTo(Ok(Some "requireBranchAdmin"): Result<string option, string>), sprintf "POST /branch/real parsed as %A" guard)

    /// Verifies that the parser behind the all-route checks reads registrations only from code in the endpoints table. A
    /// registration quoted in a literal or written outside the table never counts, a string ending in `route ` doesn't
    /// hide the registration after it, and a real registration counts on one line or several.
    [<Test>]
    member _.StartupRouteParsingCountsOnlyEndpointsTableCode() =
        let source =
            [
                "let quoted = \"\"\"POST [ route \"/quoted\" (composeHandlers requireOwnerAdmin Owner.Quoted) ]\"\"\""
                "let helper = POST [ route \"/outside\" Owner.Outside ]"
                "let endpoints ="
                "    ["
                "        GET [ route \"/\" Root.Get ]"
                "        subRoute"
                "            \"/owner\""
                "            ["
                "                let sample = \"\"\"GET [ subRoute \"/sample\" [ route \"/real\" Owner.Sample ] ]\"\"\""
                "                let label = \"route \""
                "                POST [ route \"/create\" (composeHandlers requireOwnerAdmin Owner.Create)"
                "                       |> addMetadata typeof<Owner.CreateOwnerParameters>"
                ""
                "                       route"
                "                           \"/delete\""
                "                           (composeHandlers"
                "                               requireOwnerAdmin"
                "                               Owner.Delete) ]"
                "            ]"
                "    ]"
                ""
                "let trailing = POST [ route \"/trailing\" Owner.Trailing ]"
                ""
                "let notFoundHandler = \"Not Found\""
            ]
            |> String.concat "\n"

        let registrations =
            StartupSource.parseStartupRouteRegistrationsIn source
            |> List.map (fun (method_, path, handler, _) -> method_, path, handler)

        let expected =
            [
                "GET", "/", "Root.Get"
                "POST", "/owner/create", "(composeHandlers requireOwnerAdmin Owner.Create)"
                "POST", "/owner/delete", "(composeHandlers requireOwnerAdmin Owner.Delete)"
            ]

        Assert.That((registrations = expected), Is.True, sprintf "Parsed %A" registrations)

    /// Verifies that route parsing follows the compiler where a regex scan or a simple literal scan would not: a string
    /// ending in `route ` just before a real registration, `"""` inside a `//` comment within an interpolation hole, and
    /// a bare CR ending a `//` comment. Each source is valid F#, and each must read as one guarded registration.
    [<Test>]
    member _.RouteParsingFollowsCompilerLexingAtTheEdges() =
        let branchBlock (inner: string list) =
            [
                "let endpoints ="
                "    ["
                "        subRoute"
                "            \"/branch\""
                "            ["
            ]
            @ inner
              @ [
                  "            ]"
                  "        subRoute \"/next\" []"
                  "    ]"
              ]
            |> String.concat "\n"

        let realRoute = "                POST [ route \"/real\" (composeHandlers requireBranchAdmin Branch.Real) ]"

        let cases =
            [
                "a string ending in `route ` before the registration",
                branchBlock [ "                let label = \"route \""
                              realRoute ]
                "a commented-out route after `\"\"\"` in a `//` comment inside an interpolation hole",
                branchBlock [ "                let note = $\"\"\"{ 1 // \"\"\" route \"/real\" (Branch.Real) \"\"\""
                              "                               }\"\"\""
                              realRoute ]
                "a registration after `\"\"\"` in a `//` comment inside an interpolation hole",
                branchBlock [ "                let note = $\"\"\"{ 1 // \"\"\""
                              "                               }\"\"\""
                              realRoute ]
                + "\n// \"\"\""
                "a registration after a `//` comment ended by a bare CR", branchBlock [ "                // note\r" + realRoute ]
                "a verbatim string that opens with an escaped quote, before an empty triple-quoted string",
                branchBlock [ "                let quoted = @\"\"\"quoted\""
                              realRoute
                              "                let empty = \"\"\"\"\"\""
                              "                POST [ empty ]" ]
                "the same verbatim string inside an interpolation hole",
                branchBlock [ "                let held = $\"\"\"{ @\"\"\"q\" }\"\"\""
                              realRoute ]
                "a registration with no space before its path",
                branchBlock [ "                POST [ route\"/real\" (composeHandlers requireBranchAdmin Branch.Real) ]" ]
                "an identifier ending in `'route` before the registration",
                branchBlock [ "                let x'route (path: string) (handler: string) = path"
                              "                POST [ x'route \"/real\" (Branch.Real) ]"
                              realRoute ]
                "a path written with escapes that compile to `/real`",
                branchBlock [ "                POST [ route \"/r\\101\\x61l\" (composeHandlers requireBranchAdmin Branch.Real) ]" ]
            ]

        Assert.Multiple(
            Action (fun () ->
                for name, source in cases do
                    let guard =
                        try
                            singleBranchRouteGuard (parseBranchRouteGuardsIn source) "/branch/real"
                        with
                        | ex -> Error $"{ex.GetType().Name}: {ex.Message}"

                    Assert.That(
                        guard,
                        Is.EqualTo(Ok(Some "requireBranchAdmin"): Result<string option, string>),
                        sprintf "%s: POST /branch/real parsed as %A" name guard
                    ))
        )

    /// Verifies that the guard Startup.Server.fs registers for rebase makes one permission evaluation, and five
    /// assignment reads, for a caller holding BranchWriter or BranchAdmin. Grants are synthetic and the evaluator's
    /// assignment loader is injected; nothing leaves the process. An allowed caller never reaches the middleware's logging,
    /// so this test sets no environment variable and never initializes ApplicationContext.
    [<Test>]
    member _.BranchRebaseGuardMakesOnePermissionEvaluation() =
        task {
            let guardName =
                match singleBranchRouteGuard (parseBranchRouteGuards ()) "/branch/rebase" with
                | Ok (Some guardName) -> guardName
                | Ok None -> failwith "POST /branch/rebase is registered with no permission guard."
                | Error problem -> failwith problem

            let helper, operations =
                match parseBranchGuards () |> Map.tryFind guardName with
                | Some guard -> guard
                | None -> failwith $"POST /branch/rebase uses {guardName}, which is not a Branch permission guard."

            let principal = { PrincipalType = PrincipalType.User; PrincipalId = "rebase-evaluation-count" }
            let branch = Resource.Branch(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid())

            let branchScope =
                match branch with
                | Resource.Branch (ownerId, organizationId, repositoryId, branchId) -> Scope.Branch(ownerId, organizationId, repositoryId, branchId)
                | _ -> failwith "Expected a Branch resource."

            for roleId in [ "BranchWriter"; "BranchAdmin" ] do
                let evaluations = ref 0
                let assignmentReads = ref 0
                let reached = ref false

                let loadAssignments (scope: Scope, _correlationId: string) =
                    System.Threading.Interlocked.Increment(&assignmentReads.contents)
                    |> ignore

                    if scope = branchScope then
                        Task.FromResult [ {
                                              Principal = principal
                                              Scope = scope
                                              RoleId = roleId
                                              Source = "test"
                                              SourceDetail = None
                                              CreatedAt = Grace.Shared.Utilities.getCurrentInstant ()
                                          } ]
                    else
                        Task.FromResult []

                let realEvaluator =
                    Grace.Server.Security.GracePermissionEvaluator(loadAssignments, (fun _ -> Task.FromResult []))
                    :> Grace.Server.Security.IGracePermissionEvaluator

                let countingEvaluator =
                    { new Grace.Server.Security.IGracePermissionEvaluator with
                        member _.CheckAsync(principals, claims, operation, resource) =
                            System.Threading.Interlocked.Increment(&evaluations.contents)
                            |> ignore

                            realEvaluator.CheckAsync(principals, claims, operation, resource)

                        member _.CheckForRouteAsync(principals, claims, operation, resource) =
                            System.Threading.Interlocked.Increment(&evaluations.contents)
                            |> ignore

                            realEvaluator.CheckForRouteAsync(principals, claims, operation, resource)

                        member _.CheckWithCallerVisibilityAsync(principals, claims, operation, resource, callerPrincipals) =
                            System.Threading.Interlocked.Increment(&evaluations.contents)
                            |> ignore

                            realEvaluator.CheckWithCallerVisibilityAsync(principals, claims, operation, resource, callerPrincipals)

                        member _.ReadScopeAssignmentsAsync(resource, correlationId) = realEvaluator.ReadScopeAssignmentsAsync(resource, correlationId)
                    }

                let context = Microsoft.AspNetCore.Http.DefaultHttpContext()

                context.User <-
                    System.Security.Claims.ClaimsPrincipal(
                        System.Security.Claims.ClaimsIdentity(
                            [
                                System.Security.Claims.Claim(Grace.Server.Security.PrincipalMapper.GraceUserIdClaim, principal.PrincipalId)
                            ],
                            "test"
                        )
                    )

                let services = Microsoft.Extensions.DependencyInjection.ServiceCollection()

                Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Grace.Server.Security.IGracePermissionEvaluator>(
                    services,
                    countingEvaluator
                )
                |> ignore

                context.RequestServices <- Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services)

                let fromContext = fun (_: Microsoft.AspNetCore.Http.HttpContext) -> Task.FromResult branch

                let guard =
                    match helper with
                    | "requiresPermission" -> Grace.Server.Security.AuthorizationMiddleware.requiresPermission operations.Head fromContext
                    | _ -> Grace.Server.Security.AuthorizationMiddleware.requiresAnyPermission operations fromContext

                let next =
                    fun (context: Microsoft.AspNetCore.Http.HttpContext) ->
                        reached.Value <- true
                        Task.FromResult(Some context)

                let! _ = guard next context

                Assert.That(reached.Value, Is.True, $"A {roleId} caller must pass the rebase guard {guardName}.")

                Assert.That(
                    evaluations.Value,
                    Is.EqualTo 1,
                    $"The rebase guard {guardName} made {evaluations.Value} permission evaluations for a {roleId} caller."
                )

                Assert.That(
                    assignmentReads.Value,
                    Is.EqualTo(
                        Grace.Shared.Authorization.scopesForResource branch
                        |> List.length
                    ),
                    $"The rebase guard {guardName} made {assignmentReads.Value} assignment reads for a {roleId} caller."
                )
        }

    /// Verifies that repository contained creation routes require repository write or admin operations.
    [<Test>]
    member _.RepositoryContainedCreationRoutesRequireRepositoryWriteOrAdminOperations() =
        [
            "POST", "/artifact/create"
            "POST", "/promotion-set/create"
            "POST", "/reminder/create"
            "POST", "/validation-set/create"
            "POST", "/validation-result/record"
            "POST", "/work/create"
        ]
        |> assertRoutesUseSecurity (writeOrAdmin Operation.RepositoryAdmin Operation.RepositoryWrite ResourceKind.Repository)

    /// Listing validation sets requires RepositoryRead.
    [<Test>]
    member _.ValidationSetListRequiresRepositoryRead() =
        assertRouteSecurity "POST" "/validation-set/list" (Authorized(Operation.RepositoryRead, ResourceKind.Repository))

    /// Verifies that branch annotate requires branch read and path read.
    [<Test>]
    member _.BranchAnnotateRequiresBranchReadAndPathRead() =
        assertRouteRequiresSecurity "POST" "/branch/annotate" (Authorized(Operation.BranchRead, ResourceKind.Branch))
        assertRouteRequiresSecurity "POST" "/branch/annotate" (Authorized(Operation.PathRead, ResourceKind.Path))

    /// Verifies that selected work item routes use expected policies.
    [<Test>]
    member _.SelectedWorkItemRoutesUseExpectedPolicies() =
        [
            "POST", "/work/add-summary"
            "POST", "/work/description/clear"
            "POST", "/work/description/set"
            "POST", "/work/link/artifact"
            "POST", "/work/link/promotion-set"
            "POST", "/work/link/reference"
            "POST", "/work/links/remove/artifact"
            "POST", "/work/links/remove/artifact-type"
            "POST", "/work/links/remove/promotion-set"
            "POST", "/work/links/remove/reference"
            "POST", "/work/update"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.RepositoryWrite, ResourceKind.Repository))

        [
            "POST", "/work/get"
            "POST", "/work/links/list"
            "POST", "/work/attachments/list"
            "POST", "/work/attachments/show"
            "POST", "/work/attachments/download"
        ]
        |> assertRoutesUseSecurity (Authorized(Operation.RepositoryRead, ResourceKind.Repository))

    /// Verifies that only `get` and `undelete` on the repository itself keep answering when the repository a request
    /// names is deleted; every other route that names one answers RepositoryIsDeleted (#1220).
    [<Test>]
    member _.OnlyRepositoryGetAndUndeleteStayOpenOnADeletedRepository() =
        let openRoutes =
            definitions
            |> List.filter (fun definition -> definition.OpenWhenRepositoryDeleted)
            |> List.map (fun definition -> definition.Method, definition.Path)

        Assert.That(
            openRoutes,
            Is.EquivalentTo [ "POST", "/repository/get"
                              "POST", "/repository/undelete" ]
        )

        for method_, path in openRoutes do
            Assert.That(isOpenWhenRepositoryDeleted method_ path, Is.True, $"{method_} {path}")

        Assert.That(isOpenWhenRepositoryDeleted "POST" "/branch/get", Is.False)
