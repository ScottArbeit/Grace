namespace Grace.SDK

open Grace.SDK.Common
open Grace.Shared.Parameters.DirectoryVersion
open Grace.Shared
open Grace.Types
open Grace.Types.DirectoryVersion
open Grace.Shared.Utilities
open System
open System.Collections.Generic
open System.Threading.Tasks

/// SDK entry point for directory-version lookup and content traversal endpoints.
type DirectoryVersion() =
    /// Retrieves a DirectoryVersion instance.
    static member public Get(parameters: GetParameters) =
        postServer<GetParameters, DirectoryVersionDto> (parameters |> ensureCorrelationIdIsSet, $"directory/{nameof (DirectoryVersion.Get)}")

    /// Retrieves a DirectoryVersion instance.
    static member public GetByDirectoryIds(parameters: GetByDirectoryIdsParameters) =
        postServer<GetByDirectoryIdsParameters, IEnumerable<DirectoryVersionDto>> (
            parameters |> ensureCorrelationIdIsSet,
            $"directory/{nameof (DirectoryVersion.GetByDirectoryIds)}"
        )

    /// Retrieves a DirectoryVersion instance.
    static member public GetBySha256Hash(parameters: GetBySha256HashParameters) =
        postServer<GetBySha256HashParameters, Grace.Types.Common.DirectoryVersion> (
            parameters |> ensureCorrelationIdIsSet,
            $"directory/{nameof (DirectoryVersion.GetBySha256Hash)}"
        )

    /// Retrieves a DirectoryVersion instance by its BLAKE3 hash or unique BLAKE3 prefix.
    static member public GetByBlake3Hash(parameters: GetByBlake3HashParameters) =
        postServer<GetByBlake3HashParameters, Grace.Types.Common.DirectoryVersion> (
            parameters |> ensureCorrelationIdIsSet,
            $"directory/{nameof (DirectoryVersion.GetByBlake3Hash)}"
        )

    /// Retrieves the Uri to download the .zip file for a specific DirectoryVersion.
    static member public GetZipFile(parameters: GetZipFileParameters) =
        postServer<GetZipFileParameters, Common.UriWithSharedAccessSignature> (
            parameters |> ensureCorrelationIdIsSet,
            $"directory/{nameof (DirectoryVersion.GetZipFile)}"
        )

    /// Saves a list of DirectoryVersion instances to the server.
    static member public Create(parameters: CreateParameters) =
        postServer<CreateParameters, string> (parameters |> ensureCorrelationIdIsSet, $"directory/{nameof (DirectoryVersion.Create)}")

    /// Saves a list of DirectoryVersion instances to the server.
    static member public SaveDirectoryVersions(parameters: SaveDirectoryVersionsParameters) =
        postServer<SaveDirectoryVersionsParameters, string> (
            parameters |> ensureCorrelationIdIsSet,
            $"directory/{nameof (DirectoryVersion.SaveDirectoryVersions)}"
        )

    /// Returns the DirectoryVersionIds a failed SaveDirectoryVersions, GetDirectoryVersionsRecursive, or Reference create
    /// reported as missing, or an empty array when the error is not that typed answer.
    ///
    /// A 400 answer reaches the caller with the server's serialized GraceError as its Error text, so the ids are read
    /// from that text when the error itself carries none.
    static member public GetMissingDirectoryVersionIds(error: Grace.Types.Common.GraceError) : Guid array =
        match MissingDirectoryVersions.get error with
        | [||] when
            not (String.IsNullOrWhiteSpace error.Error)
            && error
                .Error
                .TrimStart()
                .StartsWith("{", StringComparison.Ordinal)
            ->
            try
                MissingDirectoryVersions.get (deserialize<Grace.Types.Common.GraceError> error.Error)
            with
            | _ -> Array.empty
        | missingDirectoryVersionIds -> missingDirectoryVersionIds

    /// Retrieves the recursive set of DirectoryVersions from a specific DirectoryVersion.
    static member public GetDirectoryVersionsRecursive(parameters: GetParameters) =
        postServer<GetParameters, IEnumerable<DirectoryVersionDto>> (
            parameters |> ensureCorrelationIdIsSet,
            $"directory/{nameof (DirectoryVersion.GetDirectoryVersionsRecursive)}"
        )
