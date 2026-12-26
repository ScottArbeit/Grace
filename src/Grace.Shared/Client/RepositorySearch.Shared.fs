namespace Grace.Shared.Client

open System
open System.IO

/// Limits where a search for a repository may look while Grace's own tests run. Ordinary Grace processes have no limit.
/// Grace.Shared and Grace.CLI each compile this file, so it holds no state and neither one has to make it public. The limit
/// is in AppContext, which both read. A test project's runtimeconfig.json sets it before any code in the process runs.
module internal RepositorySearch =

    /// Names the AppContext value with the only directory that searches may look in. Only the tests set it. A value that isn't
    /// a full path allows no search at all.
    [<Literal>]
    let RootSetting = "Grace.Tests.RepositorySearchRoot"

    /// Says whether this process belongs to Grace's tests.
    let isLimited () = not (isNull (AppContext.GetData RootSetting))

    /// Says whether a path is inside a directory and reached without any link, from that directory down. It compares the text
    /// first and exactly, so for any other spelling it answers no without opening anything. A part that doesn't exist yet
    /// can't be a link. It never looks above the directory.
    let isInsideWithoutLinks (root: string) (path: string) =
        let separator = string Path.DirectorySeparatorChar

        let prefix =
            if isNull root then
                separator
            else
                root.TrimEnd(Path.DirectorySeparatorChar)
                + separator

        /// Says whether this entry exists and is a link of any kind.
        let isLink (entry: string) =
            let attributes = FileInfo(entry).Attributes

            int attributes <> -1
            && attributes.HasFlag FileAttributes.ReparsePoint

        if
            String.IsNullOrEmpty root
            || String.IsNullOrEmpty path
            || not (Path.IsPathFullyQualified root)
            || not (path.StartsWith(prefix, StringComparison.Ordinal))
        then
            false
        else
            let parts =
                path
                    .Substring(prefix.Length)
                    .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

            if parts
               |> Array.exists (fun part -> part = "" || part = "." || part = "..") then
                false
            else
                // Checks from the top and stops at the first link, so it never looks through one.
                parts
                |> Array.scan (fun parent part -> Path.Combine(parent, part)) (prefix.TrimEnd Path.DirectorySeparatorChar)
                |> Array.exists isLink
                |> not

    /// Says whether a search may look for this configuration file. Without a limit it always may.
    let mayLookFor (path: string) =
        match AppContext.GetData RootSetting with
        | null -> true
        | :? string as root ->
            try
                isInsideWithoutLinks root path
            with
            | :? IOException
            | :? UnauthorizedAccessException -> false
        | _ -> false
