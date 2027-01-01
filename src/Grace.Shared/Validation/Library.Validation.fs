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

    let private invalidCharacters = set [ '<'; '>'; ':'; '"'; '|'; '?'; '*' ]

    /// Returns true when a segment names a portable Windows device name. Windows counts the superscript digits ¹, ² and ³
    /// as digits in COM and LPT names, so COM¹.txt is as reserved as COM1.txt.
    let private isDeviceName (segment: string) =
        let stem = segment.Split('.')[0]

        Regex.IsMatch(stem, "^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$", RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant)

    /// Returns true when Windows would open a name Grace generates as a device. Windows also ignores spaces before the
    /// extension, so "Con .txt" is the console. Only names Grace makes itself are held to this; names people chose are
    /// validated by isDeviceName alone.
    let private opensAsDevice (segment: string) = isDeviceName ((segment.Split('.')[0]).TrimEnd(' '))

    /// Normalizes one repository-relative path and rejects every unsupported Product V1 input.
    let normalizeRepositoryRelativePath (path: string) =
        if String.IsNullOrWhiteSpace path then
            Error "A non-empty repository-relative path is required."
        else
            let normalized = path.Normalize(NormalizationForm.FormC).Replace('\\', '/')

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
                           |> Seq.exists (fun value -> Char.IsControl value || value = '\u0000' || invalidCharacters.Contains value)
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

    /// The uppercase mappings of Grace's Library name identity rule, read once per process from the pinned table.
    let private nameIdentityMappings =
        lazy
            (let mappings = Dictionary<int, int>(LibraryNameIdentityTable.MappingCount)

             for pair in LibraryNameIdentityTable.Mappings.Split([| ' '; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries) do
                 let separator = pair.IndexOf(':')

                 mappings.Add(
                     Int32.Parse(pair.AsSpan(0, separator), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                     Int32.Parse(pair.AsSpan(separator + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                 )

             if mappings.Count <> LibraryNameIdentityTable.MappingCount then
                 invalidOp "The Library name identity table is incomplete."

             mappings)

    /// Returns the identity of one normalized Library name or root path under Grace's name identity rule: each code
    /// point replaced by its uppercase from the pinned table, or kept when the table has none. Two names are the same
    /// Library name exactly when their identities are ordinally equal. The rule never consults the host's ICU, culture,
    /// or comparers, so every server agrees on it. Code points the table doesn't know, including ones newer than its
    /// Unicode version, stand for themselves.
    let nameIdentity (name: string) =
        let mappings = nameIdentityMappings.Value
        let builder = Grace.Shared.Utilities.stringBuilderPool.Get()

        try
            use mutable enumerator = name.EnumerateRunes().GetEnumerator()

            while enumerator.MoveNext() do
                let rune =
                    match mappings.TryGetValue enumerator.Current.Value with
                    | true, upper -> Rune upper
                    | false, _ -> enumerator.Current

                if rune.IsBmp then
                    builder.Append(char rune.Value) |> ignore
                else
                    builder.Append(rune.ToString()) |> ignore

            builder.ToString()
        finally
            Grace.Shared.Utilities.stringBuilderPool.Return(builder)

    /// Returns true when two normalized Library names or root paths are the same name under Grace's name identity rule.
    let sameNameIdentity left right = String.Equals(nameIdentity left, nameIdentity right, StringComparison.Ordinal)

    /// Returns true when either root owns the other root's exact path or descendants.
    let librariesOverlap left right =
        pathsEqual left right
        || left.StartsWith(right + "/", StringComparison.OrdinalIgnoreCase)
        || right.StartsWith(left + "/", StringComparison.OrdinalIgnoreCase)

    /// Returns true when either root is the other root, or holds it, under Grace's name identity rule. Slot keys and root
    /// lookup use that rule, so two roots the rule calls one path would share one slot namespace.
    let librariesOverlapByNameIdentity left right =
        let left = nameIdentity left
        let right = nameIdentity right

        String.Equals(left, right, StringComparison.Ordinal)
        || left.StartsWith(right + "/", StringComparison.Ordinal)
        || right.StartsWith(left + "/", StringComparison.Ordinal)

    /// Normalize separators for the ownership check while keeping the original path for the error message.
    let private normalizeOwnershipPath (path: string) = path.Replace('\\', '/').Trim('/')

    /// A prefix covers whole segments if it consumes the path or stops immediately before a slash.
    let private isSegmentBoundary (path: string) length = path.Length = length || (path.Length > length && path[length] = '/')

    /// Returns true when one repository-relative path is a Library root or one of its descendants.
    let configurationOwnsPath (configuration: LibraryCatalogDto) (path: string) =
        let normalizedPath = normalizeOwnershipPath path

        configuration.Libraries
        |> Array.exists (fun root ->
            not (isNull root)
            && isSegmentBoundary normalizedPath root.Length
            && normalizedPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))

    // A lookup needs to replace several root comparisons to pay for the hash, even for short prefixes.
    [<Literal>]
    let private MinimumRootsPerLength = 3

    // Long non-ASCII prefixes are expensive to hash. Bound the total number of UTF-16 characters
    // the lookup might hash per path, even when every candidate length ends at a slash.
    [<Literal>]
    let private MaximumPrefixCharsPerRoot = 4L

    // Short requests and early rejections cost less to scan than to index.
    [<Literal>]
    let private PathsBeforeIndexing = 32

    /// When enough roots share lengths, check one prefix per distinct length without allocating substrings.
    let private ownershipCheckForBatch (configuration: LibraryCatalogDto) =
        let rootCount = configuration.Libraries.Length
        let lengths = configuration.Libraries |> Array.map String.length |> Array.distinct

        if
            lengths.Length * MinimumRootsPerLength > rootCount
            || Array.sumBy int64 lengths > int64 rootCount * MaximumPrefixCharsPerRoot
        then
            configurationOwnsPath configuration
        else
            let roots = HashSet<string>(configuration.Libraries, StringComparer.OrdinalIgnoreCase)
            let lookup = roots.GetAlternateLookup<ReadOnlySpan<char>>()

            fun path ->
                let normalizedPath = normalizeOwnershipPath path

                lengths
                |> Array.exists (fun length ->
                    isSegmentBoundary normalizedPath length
                    && lookup.Contains(normalizedPath.AsSpan(0, length)))

    /// Returns the first of the paths that the catalog owns, so one catalog read judges a whole save or reference
    /// against a single catalog version.
    let tryFindOwnedPath (configuration: LibraryCatalogDto) (paths: string seq) =
        if Array.isEmpty configuration.Libraries then
            None
        elif configuration.Libraries.Length < MinimumRootsPerLength then
            paths |> Seq.tryFind (configurationOwnsPath configuration)
        else
            let mutable examined = 0
            let mutable ownsPath = configurationOwnsPath configuration

            paths
            |> Seq.tryFind (fun path ->
                if examined = PathsBeforeIndexing then
                    ownsPath <- ownershipCheckForBatch configuration

                examined <- examined + 1
                ownsPath path)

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
    /// `parentPath` is the repository-relative path of the folder the copy goes in. When the copy's full path would pass
    /// MaximumPathBytes, the stem is shortened, on a UTF-8 character boundary, until it fits; the .conflict-<operation>
    /// suffix and the extension stay (#1126). When the folder's path alone leaves no room for them, the name is the one
    /// the segment limit alone allows, whose full path is over the limit: the server refuses to place it as too long, and
    /// the client keeps that copy where it is and reports the refusal in status.
    let conflictName (parentPath: string) (name: string) (operationId: Guid) attempt =
        let baseSuffix = ($".conflict-{operationId:N}")[0..18]
        let suffix = if attempt = 0 then baseSuffix else $"{baseSuffix}.{attempt}"
        let originalExtension = Path.GetExtension name
        let bytes (value: string) = Encoding.UTF8.GetByteCount value

        /// Names the copy from a stem and an extension within a byte budget for the whole name, cutting the stem on a
        /// UTF-8 character boundary, and again while what's left spells a Windows device name. None when the suffix and
        /// the extension alone don't fit.
        let withStem budget (stem: string) extension =
            let maximumStemBytes = budget - bytes (suffix + extension)

            let rec avoidingDevices (kept: string) =
                let candidate = kept + suffix + extension

                if kept.Length > 0 && opensAsDevice candidate then
                    avoidingDevices (utf8Prefix (bytes kept - 1) kept)
                else
                    candidate

            if maximumStemBytes < 0 then
                None
            else
                Some(avoidingDevices (utf8Prefix maximumStemBytes stem))

        // The segment limit chooses the name's form. A long extension can leave room for only a few bytes of the stem,
        // and those can spell a Windows device name: "Console." and a 232-byte extension would become "Con.conflict-…".
        // Then, as when the extension alone is too long, the extension is dropped and the whole name is the stem. A name
        // that is a device name only because of spaces before its extension, such as "CON .txt", keeps its extension:
        // withStem shortens its stem until it isn't one.
        let keepsExtension =
            bytes (suffix + originalExtension) < MaximumSegmentBytes
            && not (
                isDeviceName (
                    utf8Prefix (MaximumSegmentBytes - bytes (suffix + originalExtension)) (Path.GetFileNameWithoutExtension name)
                    + suffix
                    + originalExtension
                )
            )

        let stem, extension =
            if keepsExtension then
                Path.GetFileNameWithoutExtension name, originalExtension
            else
                name, String.Empty

        let segmentName = (withStem MaximumSegmentBytes stem extension).Value

        let pathBudget = MaximumPathBytes - bytes (parentPath.Normalize(NormalizationForm.FormC)) - 1

        // The path limit shortens the stem of that same form.
        if bytes segmentName <= pathBudget then
            segmentName
        else
            withStem pathBudget stem extension |> Option.defaultValue segmentName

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
                            if normalizedLibraries |> Array.exists (librariesOverlap normalizedRoot) then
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
                    |> Array.exists (fun configured ->
                        librariesOverlap normalizedRoot configured
                        || librariesOverlapByNameIdentity normalizedRoot configured)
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

    /// Returns the stored catalog entry that removing one normalized root spelling removes, or None when no entry
    /// matches. Removal and its emptiness check both use it, so the check looks under the entry that is removed.
    let libraryToRemove (current: LibraryCatalogDto) normalizedRoot =
        current.Libraries
        |> Array.tryFind (fun configured -> pathsEqual configured normalizedRoot)

    /// Removes one stored catalog entry, matched exactly, at one exact catalog version. Finishing a saved removal uses
    /// it with the entry the deciding turn checked, so no host's comparison picks the entry again.
    let removeLibraryEntry expectedVersion newVersion (storedEntry: string) createdAt createdBy (current: LibraryCatalogDto) =
        if expectedVersion <> current.Version then
            Error OutcomeKind.StalePolicy
        elif
            not (
                current.Libraries
                |> Array.exists (fun configured -> String.Equals(configured, storedEntry, StringComparison.Ordinal))
            )
        then
            Error CatalogRejectionReason.UnsupportedPath
        else
            Ok
                {
                    RepositoryId = current.RepositoryId
                    Version = newVersion
                    Libraries =
                        current.Libraries
                        |> Array.filter (fun configured -> not (String.Equals(configured, storedEntry, StringComparison.Ordinal)))
                    CreatedAt = createdAt
                    CreatedBy = createdBy
                    PreviousVersion = Some current.Version
                }

    /// Applies one exact-version root removal after the caller has proven the Library namespace empty.
    let removeLibrary expectedVersion newVersion libraryPath createdAt createdBy (current: LibraryCatalogDto) =
        if expectedVersion <> current.Version then
            Error OutcomeKind.StalePolicy
        else
            normalizeRepositoryRelativePath libraryPath
            |> Result.mapError (fun _ -> CatalogRejectionReason.UnsupportedPath)
            |> Result.bind (fun normalizedRoot ->
                match libraryToRemove current normalizedRoot with
                | None -> Error CatalogRejectionReason.UnsupportedPath
                | Some removed -> removeLibraryEntry expectedVersion newVersion removed createdAt createdBy current)

    /// Checks the exact lowercase 64-character hexadecimal hash contract.
    let isLowercaseHash (value: string) =
        not (String.IsNullOrEmpty value)
        && value.Length = 64
        && value
           |> Seq.forall (fun character -> Char.IsAsciiHexDigit character && not (Char.IsUpper character))

    /// Checks public opaque-token size without parsing its protected contents.
    let opaqueTokenIsValid (value: string) =
        not (String.IsNullOrEmpty value)
        && Encoding.UTF8.GetByteCount value <= MaximumOpaqueTokenBytes

    /// Checks a public bootstrap or change page page size.
    let pageSizeIsValid pageSize = pageSize >= MinimumPageSize && pageSize <= MaximumPageSize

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
            | ChangeKind.UpdateContent -> hasItemId && hasContent && not hasParent && not hasName && hasUpload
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
            normalizeName parameters.DestinationName |> Result.map ignore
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
