namespace Grace.Shared.Client

open Grace.Shared.Client.Theme
open Grace.Shared
open Grace.Types.Common
open Grace.Shared.Utilities
open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Text.Json.Serialization
open System.Runtime.InteropServices

/// Contains configuration helpers.
module Configuration =

    let writeNewConfiguration = false

    // GraceConfiguration is implemented as a class, rather than a record, to allow for less brittle JSON serialization and deserialization of the configuration file.
    // Records don't handle missing values well during deserialization.
    /// Represents grace configuration.
    type GraceConfiguration() =
        /// The OwnerId of the current repository.
        member val public OwnerId: OwnerId = OwnerId.Empty with get, set
        /// The OwnerName of the current repository.
        member val public OwnerName = OwnerName String.Empty with get, set
        /// The OrganizationId of the current repository.
        member val public OrganizationId: OrganizationId = OrganizationId.Empty with get, set
        /// The OrganizationName of the current repository.
        member val public OrganizationName = OrganizationName String.Empty with get, set
        /// The RepositoryId of the current repository.
        member val public RepositoryId: RepositoryId = RepositoryId.Empty with get, set
        /// The name of the current repository.
        member val public RepositoryName = RepositoryName String.Empty with get, set
        /// The BranchId of the current branch.
        member val public BranchId: BranchId = BranchId.Empty with get, set
        /// A filtered working directory can be inspected but cannot supply a complete root for a Reference.
        member val public FilteredReferenceId: ReferenceId = ReferenceId.Empty with get, set
        /// The BranchName of the current branch.
        member val public BranchName = BranchName String.Empty with get, set
        /// The name of the default branch in the current repository.
        member val public DefaultBranchName: BranchName = String.Empty with get, set
        /// The color themes available in Grace.
        member val public Themes = [| Theme.DefaultTheme |] with get, set
        /// The style of line endings that Grace should expect to handle for the current repository.
        member val public LineEndings = LineEndings.PlatformDependent.ToString() with get, set
        /// A list of branch names to prefetch whenever they have new commits.
        member val public Prefetch = [| String.Empty |] with get, set
        /// The local root directory of the current repository.
        member val public RootDirectory = Environment.CurrentDirectory with get, set
        /// The local root directory of the current repository, rendered with '/' as a path separator.
        member val public StandardizedRootDirectory = normalizeFilePath Environment.CurrentDirectory with get, set
        /// The Grace (/.grace) directory path in this repository.
        member val public GraceDirectory = Environment.CurrentDirectory with get, set
        /// The Grace objects (/.grace/objects) directory path. This is where Grace keeps locally-cached versions of repository artifacts.
        member val public ObjectDirectory = Environment.CurrentDirectory with get, set
        /// The location of the Grace index file.
        member val public GraceStatusFile = Constants.GraceLocalStateDbFileName with get, set
        /// The location of the Grace object cache file.
        member val public GraceObjectCacheFile = Constants.GraceLocalStateDbFileName with get, set
        /// The Grace objects directory cache path. This is where Grace keeps locally-cached DirectoryVersion's.
        member val public DirectoryVersionCache = Environment.CurrentDirectory with get, set
        /// The local directory where graceconfig.json is found for this repository.
        member val public ConfigurationDirectory = Environment.CurrentDirectory with get, set
        /// The blob storage provider used by this instance of Grace to store files.
        member val public ObjectStorageProvider = ObjectStorageProvider.Unknown with get, set
        /// The Uri of the instance of Grace Server used by the current repository.
        member val public ServerUri = @"http://127.0.0.1:5000" with get, set
        /// This version of Grace.
        member val public ProgramVersion = Constants.CurrentConfigurationVersion with get, set

        /// Identifies one saved version of this file. Every save creates a new value, so a Grace Watch status that carries
        /// the same value describes the repository and Branch that this configuration selects.
        member val public ConfigurationVersionId = Guid.Empty with get, set

        /// The current format of configuration.
        member val public ConfigurationVersion = String.Empty with get, set

        /// The current list of graceignore.json entries.
        [<JsonIgnore(Condition = JsonIgnoreCondition.Always)>]
        member val public GraceIgnoreEntries = [| String.Empty |] with get, set

        /// The current list of graceignore.json entries for files.
        [<JsonIgnore(Condition = JsonIgnoreCondition.Always)>]
        member val public GraceFileIgnoreEntries = [| String.Empty |] with get, set

        /// The current list of graceignore.json entries for directories.
        [<JsonIgnore(Condition = JsonIgnoreCondition.Always)>]
        member val public GraceDirectoryIgnoreEntries = [| String.Empty |] with get, set
        // /// The list of aliases for the Grace CLI.
        // member val public Aliases = Dictionary<string, string[]>() with get, set
        /// Indicates that this instance of GraceConfiguration has been populated.
        [<JsonIgnore(Condition = JsonIgnoreCondition.Always)>]
        member val public IsPopulated = false with get, set

        /// Returns the display representation for this value.
        override this.ToString() = serialize this

    let mutable private graceConfiguration = GraceConfiguration()

    /// Writes the repository Grace configuration JSON to the specified config file path with a new ConfigurationVersionId.
    let saveConfigFile graceConfigurationFilePath (graceConfiguration: GraceConfiguration) =
        graceConfiguration.ConfigurationVersionId <- Guid.NewGuid()
        let json = serialize graceConfiguration
        File.WriteAllText(graceConfigurationFilePath, json)

    /// Walks upward from a directory to locate the repository Grace configuration file.
    let private findGraceConfigurationFileFrom (directory: DirectoryInfo) =
        let mutable currentDirectory = directory
        let mutable graceConfigPath = String.Empty

        while String.IsNullOrEmpty(graceConfigPath)
              && not (isNull currentDirectory) do
            let fullPath = Path.Combine(currentDirectory.FullName, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)

            if
                RepositorySearch.mayLookFor fullPath
                && File.Exists(fullPath)
            then
                graceConfigPath <- fullPath
            else
                currentDirectory <- currentDirectory.Parent

        if not (String.IsNullOrEmpty(graceConfigPath)) then
            Ok graceConfigPath
        else
            Error $"No {Constants.GraceConfigFileName} file found along current path. Please run `grace config write` to create one."

    /// Walks upward from the current directory to locate the repository Grace configuration file.
    let private findGraceConfigurationFile () =
        try
            let mutable currentDirectory = DirectoryInfo(Environment.CurrentDirectory)

            if currentDirectory.FullName = Environment.SystemDirectory then
                // This happens when this is running from a Windows app, and we want to know where it is
                currentDirectory <- DirectoryInfo(Path.GetDirectoryName(Environment.ProcessPath))
            // Other ways I've tried to get the current directory:
            // let mutable currentDirectory = DirectoryInfo(Path.GetDirectoryName(Environment.ProcessPath))
            // let mutable currentDirectory = DirectoryInfo(Process.GetCurrentProcess().StartInfo.WorkingDirectory)
            findGraceConfigurationFileFrom currentDirectory
        with
        | :? System.IO.IOException as ex -> Error $"Exception while parsing directory paths: {ex.Message}"
        | ex -> Error $"Exception: {ex.Message}"

    /// Reports whether a Grace configuration file can be found from the current directory.
    let configurationFileExists () =
        match findGraceConfigurationFile () with
        | Ok _ -> true
        | Error _ -> false

    /// Parses configuration file.
    let private parseConfigurationFile graceConfigurationFilePath =
        try
            // Read configuration into a stream from file path specified by graceConfigurationFilePath
            use stream = new FileStream(graceConfigurationFilePath, FileMode.Open, FileAccess.Read, FileShare.Read)
            // Read the stream into a buffer
            let buffer = Array.zeroCreate<byte> (int stream.Length)
            stream.Read(buffer, 0, buffer.Length) |> ignore
            // Deserialize the JSON configuration file into a GraceConfiguration object
            let graceConfiguration = JsonSerializer.Deserialize<GraceConfiguration>(buffer, Constants.JsonSerializerOptions)

            if obj.ReferenceEquals(graceConfiguration, null) then
                Error "Configuration file is empty or invalid JSON."
            else
                Ok graceConfiguration
        with
        | ex -> Error ex.Message

    /// Gets grace ignore entries.
    let private getGraceIgnoreEntries graceIgnorePath =
        if File.Exists(graceIgnorePath) then
            File.ReadAllLines(graceIgnorePath)
            |> Seq.map (fun graceIgnoreLine ->
                let commentIndex = graceIgnoreLine.IndexOf('#')

                if commentIndex = -1 then
                    graceIgnoreLine.Trim()
                else
                    graceIgnoreLine.Substring(0, commentIndex).Trim())
            |> Seq.filter (fun graceIgnoreLine -> (not (String.IsNullOrEmpty(graceIgnoreLine))))
            |> Seq.toArray
        else
            Array.empty

    /// Splits .graceignore entries into file and directory ignore patterns on a loaded configuration.
    let private populateGraceIgnoreFields (graceConfiguration: GraceConfiguration) graceIgnoreEntries =
        graceConfiguration.GraceIgnoreEntries <- graceIgnoreEntries

        graceConfiguration.GraceFileIgnoreEntries <-
            graceIgnoreEntries
            |> Array.where (fun graceIgnoreLine -> not <| pathContainsSeparator graceIgnoreLine)

        graceConfiguration.GraceDirectoryIgnoreEntries <-
            graceIgnoreEntries
            |> Array.where (fun graceIgnoreLine -> pathContainsSeparator graceIgnoreLine)
            |> Array.map (fun graceIgnoreLine -> $"*{graceIgnoreLine}")

    /// Derives root, .grace, object-cache, and directory-version cache paths from the config file location.
    let private populateConfigurationPaths (graceConfigurationFilePath: string) (graceConfiguration: GraceConfiguration) =
        let graceConfigurationDirectory = Path.GetDirectoryName(graceConfigurationFilePath)

        graceConfiguration.RootDirectory <- Path.GetFullPath(Path.Combine(graceConfigurationDirectory, ".."))
        graceConfiguration.GraceDirectory <- Path.GetFullPath(graceConfigurationDirectory)

        graceConfiguration.ObjectDirectory <- Path.GetFullPath(Path.Combine(graceConfigurationDirectory, Constants.GraceObjectsDirectory))

        let graceLocalStateDbPath = Path.Combine(graceConfiguration.GraceDirectory, Constants.GraceLocalStateDbFileName)

        graceConfiguration.GraceStatusFile <- graceLocalStateDbPath
        graceConfiguration.GraceObjectCacheFile <- graceLocalStateDbPath

        graceConfiguration.DirectoryVersionCache <- Path.GetFullPath(Path.Combine(graceConfigurationDirectory, Constants.GraceDirectoryVersionCacheName))

        graceConfiguration.ConfigurationDirectory <- FileInfo(graceConfigurationFilePath).DirectoryName

        graceConfiguration

    /// Loads ignore entries and derived paths, then marks the repository configuration as populated.
    let private populateDerivedFields graceConfigurationFilePath graceConfiguration =
        let graceConfiguration = populateConfigurationPaths graceConfigurationFilePath graceConfiguration
        let graceIgnoreFullPath = (Path.Combine(graceConfiguration.RootDirectory, Constants.GraceIgnoreFileName))

        let graceIgnoreEntries = getGraceIgnoreEntries graceIgnoreFullPath

        populateGraceIgnoreFields graceConfiguration graceIgnoreEntries

        graceConfiguration.IsPopulated <- true
        graceConfiguration

    /// Represents grace ignore inspection.
    type GraceIgnoreInspection =
        {
            Path: string
            Exists: bool
            Entries: string array
            FileEntries: string array
            DirectoryEntries: string array
            ErrorMessage: string option
        }

    /// Represents the grace configuration inspection contract.
    type GraceConfigurationInspection = { Path: string; RootDirectory: string; Configuration: GraceConfiguration; Ignore: GraceIgnoreInspection }

    /// Represents grace configuration inspection error.
    type GraceConfigurationInspectionError =
        | ConfigurationFileNotFound of string
        | ConfigurationFileMalformed of path: string * message: string

    /// Attempts to get grace ignore entries.
    let private tryGetGraceIgnoreEntries graceIgnorePath =
        try
            Ok(getGraceIgnoreEntries graceIgnorePath)
        with
        | ex -> Error $"Exception: {ex.Message}{Environment.NewLine}Stack trace: {ex.StackTrace}"

    /// Reads .graceignore from a repository root and returns parsed file, directory, and error details.
    let inspectGraceIgnore rootDirectory =
        let graceIgnorePath = Path.Combine(rootDirectory, Constants.GraceIgnoreFileName)
        let exists = File.Exists(graceIgnorePath)

        let entries, errorMessage =
            let pathKindError =
                if Directory.Exists(graceIgnorePath) then
                    Some $"Configured {Constants.GraceIgnoreFileName} path is not a file."
                elif exists then
                    None
                else
                    try
                        File.GetAttributes(graceIgnorePath) |> ignore

                        Some $"Configured {Constants.GraceIgnoreFileName} path is not a file."
                    with
                    | :? FileNotFoundException
                    | :? DirectoryNotFoundException -> None
                    | ex -> Some $"Could not inspect configured {Constants.GraceIgnoreFileName} path: {ex.Message}"

            match pathKindError with
            | Some errorMessage -> Array.empty, Some errorMessage
            | None ->
                match tryGetGraceIgnoreEntries graceIgnorePath with
                | Ok entries -> entries, None
                | Error errorMessage -> Array.empty, Some errorMessage

        {
            Path = graceIgnorePath
            Exists = exists
            Entries = entries
            FileEntries =
                entries
                |> Array.where (fun graceIgnoreLine -> not <| pathContainsSeparator graceIgnoreLine)
            DirectoryEntries =
                entries
                |> Array.where (fun graceIgnoreLine -> pathContainsSeparator graceIgnoreLine)
            ErrorMessage = errorMessage
        }

    /// Reads the configuration that a search for its file found, and sets its paths from where that file is.
    let private inspectFoundConfiguration found =
        match found with
        | Error errorMessage -> Error(ConfigurationFileNotFound errorMessage)
        | Ok graceConfigurationFilePath ->
            match parseConfigurationFile graceConfigurationFilePath with
            | Error errorMessage -> Error(ConfigurationFileMalformed(graceConfigurationFilePath, errorMessage))
            | Ok graceConfigurationFromFile ->
                let configuration = populateConfigurationPaths graceConfigurationFilePath graceConfigurationFromFile
                let ignore = inspectGraceIgnore configuration.RootDirectory
                populateGraceIgnoreFields configuration ignore.Entries
                configuration.IsPopulated <- true

                Ok { Path = graceConfigurationFilePath; RootDirectory = configuration.RootDirectory; Configuration = configuration; Ignore = ignore }

    /// Attempts to inspect current directory configuration.
    let tryInspectCurrentDirectoryConfiguration () =
        findGraceConfigurationFile ()
        |> inspectFoundConfiguration

    /// Attempts to inspect the configuration that applies to the given directory, whatever the current directory is.
    /// Changes no files and no cached configuration.
    let tryInspectDirectoryConfiguration (directory: string) =
        findGraceConfigurationFileFrom (DirectoryInfo(directory))
        |> inspectFoundConfiguration

    /// Checks whether cached configuration still belongs to the current working directory tree.
    let private isCurrentDirectoryWithinRoot (rootDirectory: string) =
        if String.IsNullOrWhiteSpace rootDirectory then
            false
        else
            /// Normalizes normalize.
            let normalize (path: string) =
                Path
                    .GetFullPath(path)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + string Path.DirectorySeparatorChar

            let normalizedRoot = normalize rootDirectory
            let normalizedCurrent = normalize Environment.CurrentDirectory

            normalizedCurrent.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase)

    /// Loads the repository configuration for the current directory without writing files or console output.
    let tryCurrent () =
        if graceConfiguration.IsPopulated
           && isCurrentDirectoryWithinRoot graceConfiguration.RootDirectory then
            Ok graceConfiguration
        else
            match tryInspectCurrentDirectoryConfiguration () with
            | Ok inspection ->
                graceConfiguration <- inspection.Configuration
                Ok graceConfiguration
            | Error error -> Error error

    /// Gets the current repository configuration or fails when the current directory is not configured.
    let private getGraceConfiguration () =
        match tryCurrent () with
        | Ok configuration -> configuration
        | Error (ConfigurationFileNotFound errorMessage) -> invalidOp errorMessage
        | Error (ConfigurationFileMalformed (path, errorMessage)) -> invalidOp $"Could not read the Grace configuration file '{path}'. {errorMessage}"

    // graceConfiguration <- GraceConfiguration()
    // graceConfiguration.IsPopulated <- true
    // graceConfiguration

    /// The current configuration of Grace in this repository.
    let Current () = getGraceConfiguration ()

    /// Marks cached repository configuration as stale so the next read reloads it from disk.
    let resetConfiguration () = graceConfiguration.IsPopulated <- false

    /// Makes default settings current for the working directory without writing them. resetConfiguration discards them.
    let useDefaultConfiguration () =
        graceConfiguration <-
            GraceConfiguration()
            |> populateDerivedFields (Path.Combine(Environment.CurrentDirectory, Constants.GraceConfigDirectory, Constants.GraceConfigFileName))

    /// Saves the Grace configuration file after updates. Makes a backup of the previous version of the file.
    let updateConfiguration (newConfiguration: GraceConfiguration) =
        let currentConfiguration = Current()

        try
            File.Copy(
                Path.Combine(currentConfiguration.ConfigurationDirectory, Constants.GraceConfigFileName),
                Path.Combine(currentConfiguration.ConfigurationDirectory, $"{Constants.GraceConfigFileName}.backup"),
                overwrite = true
            )

            newConfiguration
            |> saveConfigFile (Path.Combine(currentConfiguration.ConfigurationDirectory, Constants.GraceConfigFileName))
        with
        | ex ->
            resetConfiguration ()
            reraise ()

        graceConfiguration <- newConfiguration

    /// Contains colors helpers.
    module Colors =
        /// The configured themes, or the default theme when the configuration file is missing or can't be read.
        /// This runs while the module initializes, so an exception here would break every later use of Configuration.
        /// The command that needs the configuration reports the problem.
        let themes =
            match tryCurrent () with
            | Ok configuration -> configuration.Themes
            | Error _ -> [| Theme.DefaultTheme |]

        let theme = themes[0]
        let Added = theme.DisplayColorOptions[DisplayColor.Added]
        let Deemphasized = theme.DisplayColorOptions[DisplayColor.Deemphasized]
        let Deleted = theme.DisplayColorOptions[DisplayColor.Deleted]
        let Changed = theme.DisplayColorOptions[DisplayColor.Changed]
        let Error = theme.DisplayColorOptions[DisplayColor.Error]
        let Important = theme.DisplayColorOptions[DisplayColor.Important]
        let Highlighted = theme.DisplayColorOptions[DisplayColor.Highlighted]
        let Verbose = theme.DisplayColorOptions[DisplayColor.Verbose]
