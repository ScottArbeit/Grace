namespace Grace.Shared.Validation

open Grace.Shared.Parameters.Library
open Grace.Types.Library
open NodaTime
open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Text
open System.Text.RegularExpressions

/// Implements the portable path and exact change-shape rules for Library Content.
module Library =

    [<Literal>]
    let MaximumRootCount = 128

    [<Literal>]
    let MaximumSegmentBytes = 255

    [<Literal>]
    let MaximumPathBytes = 1024

    [<Literal>]
    let MaximumOpaqueTokenBytes = 2048

    [<Literal>]
    let MinimumPageSize = 1

    [<Literal>]
    let MaximumPageSize = 2000

    let private invalidCharacters =
        set [ '<'
              '>'
              ':'
              '"'
              '|'
              '?'
              '*' ]

    /// Returns true when a segment names a portable Windows device name. Windows counts the superscript digits ¹, ² and ³
    /// as digits in COM and LPT names, so COM¹.txt is as reserved as COM1.txt.
    let private isDeviceName (segment: string) =
        let stem = segment.Split('.')[0]

        Regex.IsMatch(
            stem,
            "^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$",
            RegexOptions.IgnoreCase
            ||| RegexOptions.CultureInvariant
        )

    /// Normalizes one repository-relative path and rejects every unsupported Product V1 input.
    let normalizeRepositoryRelativePath (path: string) =
        if String.IsNullOrWhiteSpace path then
            Error "A non-empty repository-relative path is required."
        else
            let normalized =
                path
                    .Normalize(NormalizationForm.FormC)
                    .Replace('\\', '/')

            if
                normalized.StartsWith('/')
                || normalized.EndsWith('/')
                || Path.IsPathRooted normalized
                || Regex.IsMatch(normalized, "^[A-Za-z]:")
                || normalized.Contains("://", StringComparison.Ordinal)
            then
                Error "Absolute, rooted, URI, drive, and trailing-slash paths are unsupported."
            elif Encoding.UTF8.GetByteCount normalized > MaximumPathBytes then
                Error $"A normalized path must not exceed {MaximumPathBytes} UTF-8 bytes."
            else
                let segments = normalized.Split('/')

                let invalidSegment =
                    segments
                    |> Array.tryFind (fun segment ->
                        String.IsNullOrEmpty segment
                        || segment = "."
                        || segment = ".."
                        || segment.EndsWith(' ')
                        || segment.EndsWith('.')
                        || Encoding.UTF8.GetByteCount segment > MaximumSegmentBytes
                        || segment
                           |> Seq.exists (fun value ->
                               Char.IsControl value
                               || value = '\u0000'
                               || invalidCharacters.Contains value)
                        || isDeviceName segment)

                match invalidSegment with
                | Some _ -> Error "The path contains an unsupported portable segment."
                | None when String.Equals(segments[0], ".grace", StringComparison.OrdinalIgnoreCase) ->
                    Error "The .grace directory is reserved for Grace internal state."
                | None -> Ok normalized

    /// Normalizes one namespace segment without accepting a multi-segment path.
    let normalizeName (name: string) =
        normalizeRepositoryRelativePath name
        |> Result.bind (fun normalized ->
            if normalized.Contains('/') then
                Error "A Library name must contain exactly one segment."
            else
                Ok normalized)

    /// Applies case-insensitive portable equality to two normalized paths.
    let pathsEqual left right = String.Equals(left, right, StringComparison.OrdinalIgnoreCase)

    /// Returns true for the characters that can be equal to another character under a case-insensitive ordinal
    /// comparison. Every BMP character is a candidate, because .NET asks the host's ICU about BMP characters, and that
    /// ICU can know letters this runtime's own Unicode data calls unassigned. A character outside the BMP is a candidate
    /// only when this runtime's data assigns it, because .NET compares those with its own casing data, never ICU's.
    let private mayHaveCasePartner (scalar: int) =
        scalar <= 0xFFFF
        || match Rune.GetUnicodeCategory(Rune scalar) with
           | UnicodeCategory.OtherNotAssigned
           | UnicodeCategory.PrivateUse -> false
           | _ -> true

    /// Maps each character that a comparison calls equal to some other character onto the lowest code point in that
    /// group. Grace passes OrdinalIgnoreCase. .NET doesn't expose the casing data OrdinalIgnoreCase uses, so the groups
    /// come from asking the comparison itself. ToUpperInvariant can't stand in for it: the two disagree on ſ (U+017F),
    /// and on letters one casing source knows and the other doesn't.
    let caseGroupRepresentatives (equality: IEqualityComparer<string>) =
        let firstInGroup = Dictionary<string, int>(equality)
        let representatives = Dictionary<int, int>()

        for scalar in 0..0x10FFFF do
            if Rune.IsValid scalar && mayHaveCasePartner scalar then
                let text = Rune(scalar).ToString()

                match firstInGroup.TryGetValue text with
                | true, first ->
                    representatives[first] <- first
                    representatives[scalar] <- first
                | false, _ -> firstInGroup[text] <- scalar

        representatives :> IReadOnlyDictionary<int, int>

    /// The OrdinalIgnoreCase groups pathEqualityKey uses, built once per process on first use.
    let private ordinalIgnoreCaseGroups = lazy (caseGroupRepresentatives StringComparer.OrdinalIgnoreCase)

    /// Returns the text two normalized paths share exactly when pathsEqual calls them equal, so a key built from it
    /// matches the comparison it stands for. OrdinalIgnoreCase compares one character at a time, so mapping each
    /// character to its group's representative is enough.
    let pathEqualityKey (path: string) =
        let representatives = ordinalIgnoreCaseGroups.Value
        let builder = Grace.Shared.Utilities.stringBuilderPool.Get()

        try
            use mutable enumerator = path.EnumerateRunes().GetEnumerator()

            while enumerator.MoveNext() do
                let rune =
                    match representatives.TryGetValue enumerator.Current.Value with
                    | true, representative -> Rune representative
                    | false, _ -> enumerator.Current

                if rune.IsBmp then
                    builder.Append(char rune.Value) |> ignore
                else
                    builder.Append(rune.ToString()) |> ignore

            builder.ToString()
        finally
            Grace.Shared.Utilities.stringBuilderPool.Return(builder)

    /// Returns true when either root owns the other root's exact path or descendants.
    let librariesOverlap left right =
        pathsEqual left right
        || left.StartsWith(right + "/", StringComparison.OrdinalIgnoreCase)
        || right.StartsWith(left + "/", StringComparison.OrdinalIgnoreCase)

    /// Returns true when one normalized repository-relative path belongs to the exact root policy.
    let configurationOwnsPath (configuration: LibraryCatalogDto) (path: string) =
        let normalizedPath = path.Replace('\\', '/').Trim('/')

        configuration.Libraries
        |> Array.exists (fun root ->
            pathsEqual normalizedPath root
            || normalizedPath.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))

    /// Returns the first of the paths that the catalog owns, so one catalog read judges a whole save or reference
    /// against a single catalog version.
    let tryFindOwnedPath (configuration: LibraryCatalogDto) (paths: string seq) =
        if Array.isEmpty configuration.Libraries then
            None
        else
            paths
            |> Seq.tryFind (configurationOwnsPath configuration)

    /// Retains the longest whole-rune prefix that fits one UTF-8 byte budget.
    let private utf8Prefix maximumBytes (value: string) =
        let builder = Grace.Shared.Utilities.stringBuilderPool.Get()

        try
            let mutable bytes = 0
            let mutable keepGoing = true
            use mutable enumerator = value.EnumerateRunes().GetEnumerator()

            while keepGoing && enumerator.MoveNext() do
                let text = enumerator.Current.ToString()
                let count = Encoding.UTF8.GetByteCount text

                if bytes + count <= maximumBytes then
                    builder.Append text |> ignore
                    bytes <- bytes + count
                else
                    keepGoing <- false

            builder.ToString()
        finally
            Grace.Shared.Utilities.stringBuilderPool.Return(builder)

    /// Names the sibling where Grace keeps a second version of a Library file: the server's conflict copy of a stale
    /// save, and the client's copy of a save it found where an incoming change was going. One rule, so people see one
    /// name for "Grace kept both". Attempt 0 is the first choice; later attempts add a number when that name is taken.
    let conflictName (name: string) (operationId: Guid) attempt =
        let baseSuffix = ($".conflict-{operationId:N}")[0..18]
        let suffix = if attempt = 0 then baseSuffix else $"{baseSuffix}.{attempt}"
        let originalExtension = Path.GetExtension name

        let withStem stem extension =
            let maximumStemBytes =
                MaximumSegmentBytes
                - Encoding.UTF8.GetByteCount(suffix + extension)

            utf8Prefix maximumStemBytes stem
            + suffix
            + extension

        // Without the extension, the whole name is the stem. That form starts with the original name, or with more of it
        // than any device name holds, so it is portable whenever the original name is.
        let wholeNameStem = withStem name String.Empty

        if Encoding.UTF8.GetByteCount(suffix + originalExtension) < MaximumSegmentBytes then
            // A long extension can leave room for only a few bytes of the stem, and those can spell a Windows device
            // name: "Console." and a 232-byte extension would become "Con.conflict-…". Drop the extension instead.
            let keptExtension = withStem (Path.GetFileNameWithoutExtension name) originalExtension

            if isDeviceName keptExtension then wholeNameStem else keptExtension
        else
            wholeNameStem

    /// Normalizes and sorts one complete root set while enforcing uniqueness, overlap, and count bounds.
    let normalizeLibraries (libraries: string array) =
        if isNull libraries then
            Error "Libraries are required."
        elif libraries.Length > MaximumRootCount then
            Error $"A repository may configure at most {MaximumRootCount} Libraries."
        else
            libraries
            |> Array.fold
                (fun state root ->
                    state
                    |> Result.bind (fun normalizedLibraries ->
                        normalizeRepositoryRelativePath root
                        |> Result.bind (fun normalizedRoot ->
                            if
                                normalizedLibraries
                                |> Array.exists (librariesOverlap normalizedRoot)
                            then
                                Error "Library libraries must be unique and non-overlapping."
                            else
                                Ok(Array.append normalizedLibraries [| normalizedRoot |]))))
                (Ok Array.empty)
            |> Result.map (Array.sortWith (fun left right -> StringComparer.OrdinalIgnoreCase.Compare(left, right)))

    /// Applies one exact-version root add after the caller has proven outgoing-system emptiness.
    let addLibrary expectedVersion newVersion libraryPath createdAt createdBy (current: LibraryCatalogDto) =
        if expectedVersion <> current.Version then
            Error OutcomeKind.StalePolicy
        elif current.Libraries.Length >= MaximumRootCount then
            Error CatalogRejectionReason.LibraryLimitExceeded
        else
            normalizeRepositoryRelativePath libraryPath
            |> Result.mapError (fun _ -> CatalogRejectionReason.UnsupportedPath)
            |> Result.bind (fun normalizedRoot ->
                if
                    current.Libraries
                    |> Array.exists (librariesOverlap normalizedRoot)
                then
                    Error CatalogRejectionReason.LibraryOverlap
                else
                    normalizeLibraries (Array.append current.Libraries [| normalizedRoot |])
                    |> Result.mapError (fun _ -> CatalogRejectionReason.LibraryOverlap)
                    |> Result.map (fun libraries ->
                        {
                            RepositoryId = current.RepositoryId
                            Version = newVersion
                            Libraries = libraries
                            CreatedAt = createdAt
                            CreatedBy = createdBy
                            PreviousVersion = Some current.Version
                        }))

    /// Applies one exact-version root removal after the caller has proven the Library namespace empty.
    let removeLibrary expectedVersion newVersion libraryPath createdAt createdBy (current: LibraryCatalogDto) =
        if expectedVersion <> current.Version then
            Error OutcomeKind.StalePolicy
        else
            normalizeRepositoryRelativePath libraryPath
            |> Result.mapError (fun _ -> CatalogRejectionReason.UnsupportedPath)
            |> Result.bind (fun normalizedRoot ->
                let retained =
                    current.Libraries
                    |> Array.filter (fun configured -> not (pathsEqual configured normalizedRoot))

                if retained.Length = current.Libraries.Length then
                    Error CatalogRejectionReason.UnsupportedPath
                else
                    Ok
                        {
                            RepositoryId = current.RepositoryId
                            Version = newVersion
                            Libraries = retained
                            CreatedAt = createdAt
                            CreatedBy = createdBy
                            PreviousVersion = Some current.Version
                        })

    /// Checks the exact lowercase 64-character hexadecimal hash contract.
    let isLowercaseHash (value: string) =
        not (String.IsNullOrEmpty value)
        && value.Length = 64
        && value
           |> Seq.forall (fun character ->
               Char.IsAsciiHexDigit character
               && not (Char.IsUpper character))

    /// Checks public opaque-token size without parsing its protected contents.
    let opaqueTokenIsValid (value: string) =
        not (String.IsNullOrEmpty value)
        && Encoding.UTF8.GetByteCount value
           <= MaximumOpaqueTokenBytes

    /// Checks a public bootstrap or change page page size.
    let pageSizeIsValid pageSize =
        pageSize >= MinimumPageSize
        && pageSize <= MaximumPageSize

    /// Validates the exact allowed and forbidden field combination for one change kind.
    let validateChangeShape (parameters: SubmitLibraryChangeParameters) =
        let hasItemId = parameters.ItemId.HasValue
        let hasNamespace = parameters.NamespacePrecondition.IsSome
        let hasContent = parameters.ContentPrecondition.IsSome
        let hasParent = parameters.DestinationParent.IsSome
        let hasName = not (isNull parameters.DestinationName)
        let hasUpload = parameters.UploadSessionId.HasValue

        let valid =
            match parameters.ChangeKind with
            | ChangeKind.CreateFile ->
                not hasItemId
                && not hasNamespace
                && not hasContent
                && hasParent
                && hasName
                && hasUpload
            | ChangeKind.CreateDirectory ->
                not hasItemId
                && not hasNamespace
                && not hasContent
                && hasParent
                && hasName
                && not hasUpload
            | ChangeKind.UpdateContent ->
                hasItemId
                && hasContent
                && not hasParent
                && not hasName
                && hasUpload
            | ChangeKind.Rename ->
                hasItemId
                && hasNamespace
                && not hasContent
                && not hasParent
                && hasName
                && not hasUpload
            | ChangeKind.Move ->
                hasItemId
                && hasNamespace
                && not hasContent
                && hasParent
                && not hasName
                && not hasUpload
            | ChangeKind.Delete when parameters.ItemKind = ItemKind.File ->
                hasItemId
                && hasNamespace
                && hasContent
                && not hasParent
                && not hasName
                && not hasUpload
            | ChangeKind.Delete when parameters.ItemKind = ItemKind.Directory ->
                hasItemId
                && hasNamespace
                && not hasContent
                && not hasParent
                && not hasName
                && not hasUpload
            | _ -> false

        // A root parent names its Library and an item parent names its folder, never both. The actor can't place an item
        // under any other shape, so it is refused here with a 400.
        let parentIsWellFormed =
            match parameters.DestinationParent with
            | Some { Kind = "root"; LibraryPath = Some _; ItemId = None }
            | Some { Kind = "item"; LibraryPath = None; ItemId = Some _ }
            | None -> true
            | Some _ -> false

        if not valid then
            Error "The change fields do not match the selected change and item kinds."
        elif not parentIsWellFormed then
            Error "A Library parent is either a root with a Library path or an item with an item ID."
        elif hasName then
            // A create or rename names one portable segment. Checking it here answers a bad name with a 400 instead of
            // letting the actor throw on it.
            normalizeName parameters.DestinationName
            |> Result.map ignore
        else
            Ok()

    /// Converts one valid public parameter object into the closed actor command union.
    let toChangeCommand repositoryId (parameters: SubmitLibraryChangeParameters) =
        let requestHashInput =
            $"{repositoryId:D}|{parameters.OperationId:D}|{parameters.ChangeKind}|{parameters.ItemKind}|{parameters.ItemId}|{parameters.NamespacePrecondition}|{parameters.ContentPrecondition}|{parameters.DestinationParent}|{parameters.DestinationName}|{parameters.UploadSessionId}"

        let requestHash =
            requestHashInput
            |> Encoding.UTF8.GetBytes
            |> Security.Cryptography.SHA256.HashData
            |> Convert.ToHexString
            |> fun value -> value.ToLowerInvariant()

        match parameters.ChangeKind with
        | ChangeKind.CreateFile ->
            LibraryChangeCommand.CreateFile(
                parameters.OperationId,
                requestHash,
                parameters.DestinationParent.Value,
                parameters.DestinationName,
                parameters.UploadSessionId.Value
            )
        | ChangeKind.CreateDirectory ->
            LibraryChangeCommand.CreateDirectory(parameters.OperationId, requestHash, parameters.DestinationParent.Value, parameters.DestinationName)
        | ChangeKind.UpdateContent ->
            LibraryChangeCommand.UpdateContent(
                parameters.OperationId,
                requestHash,
                parameters.ItemId.Value,
                parameters.NamespacePrecondition,
                parameters.ContentPrecondition.Value,
                parameters.UploadSessionId.Value
            )
        | ChangeKind.Rename ->
            LibraryChangeCommand.Rename(
                parameters.OperationId,
                requestHash,
                parameters.ItemId.Value,
                parameters.NamespacePrecondition.Value,
                parameters.DestinationName
            )
        | ChangeKind.Move ->
            LibraryChangeCommand.Move(
                parameters.OperationId,
                requestHash,
                parameters.ItemId.Value,
                parameters.NamespacePrecondition.Value,
                parameters.DestinationParent.Value
            )
        | ChangeKind.Delete ->
            LibraryChangeCommand.Delete(
                parameters.OperationId,
                requestHash,
                parameters.ItemId.Value,
                parameters.NamespacePrecondition.Value,
                parameters.ContentPrecondition
            )
        | _ -> invalidArg (nameof parameters) "The Library change kind is unsupported."
