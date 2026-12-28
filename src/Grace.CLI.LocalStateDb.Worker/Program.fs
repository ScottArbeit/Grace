namespace Grace.CLI.LocalStateDb.Worker

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Grace.CLI
open Grace.Types.Common
open NodaTime

/// Hosts the command-line entry points for this executable.
module Program =
    /// Runs the command workflow with the supplied inputs.
    let private run (dbPath: string) (rootId: Guid) (rootSha256Hash: string) (rootBlake3Hash: string) (iterations: int) =
        task {
            let baseTicks =
                SystemClock
                    .Instance
                    .GetCurrentInstant()
                    .ToUnixTimeTicks()

            let mutable index = 0

            while index < iterations do
                let ticks = baseTicks + int64 index

                let rootDirectory =
                    LocalDirectoryVersion.CreateWithHashes
                        rootId
                        Guid.Empty
                        Guid.Empty
                        Guid.Empty
                        "."
                        rootSha256Hash
                        rootBlake3Hash
                        (System.Collections.Generic.List<DirectoryVersionId>())
                        (System.Collections.Generic.List<LocalFileVersion>())
                        0L
                        DateTime.UtcNow

                let graceIndex = GraceIndex()
                graceIndex.TryAdd(rootId, rootDirectory) |> ignore

                let status =
                    { GraceStatus.Default with
                        Index = graceIndex
                        RootDirectoryId = rootId
                        RootDirectorySha256Hash = rootSha256Hash
                        LastSuccessfulFileUpload = Instant.FromUnixTimeTicks(ticks)
                        LastSuccessfulDirectoryVersionUpload = Instant.FromUnixTimeTicks(ticks)
                    }

                do! LocalStateDb.applyStatusIncremental dbPath status Seq.empty Seq.empty
                index <- index + 1
        }

    /// Holds a supplied lease path until the test process terminates this helper.
    let private holdFileLease (leasePath: string) (readyFile: string) =
        task {
            Directory.CreateDirectory(Path.GetDirectoryName(leasePath))
            |> ignore

            use _lease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)

            File.WriteAllText(readyFile, "held")
            do! Task.Delay(Timeout.Infinite, CancellationToken.None)
        }

    /// Writes a file the first time this process fails to open the initialization lock because another process holds it.
    /// The runtime reports the exception before the product code catches it, so the test learns about a refused attempt without a product change.
    let private reportFirstRefusedInitLock (dbPath: string) (blockedFile: string) =
        let lockPath = Path.GetFullPath(dbPath) + ".init.lock"
        let reported = ref 0

        AppDomain.CurrentDomain.FirstChanceException.Add (fun args ->
            match args.Exception with
            | :? FileNotFoundException
            | :? DirectoryNotFoundException -> ()
            | :? IOException as ex when
                ex.Message.Contains(lockPath, StringComparison.Ordinal)
                && Interlocked.Exchange(reported, 1) = 0
                ->
                File.WriteAllText(blockedFile, ex.Message)
            | _ -> ())

    /// Runs the process entry point.
    [<EntryPoint>]
    let main argv =
        try
            if argv.Length = 3 && argv[0] = "hold-file-lease" then
                holdFileLease argv[1] argv[2]
                |> fun task -> task.GetAwaiter().GetResult()

                0
            elif argv.Length < 5 then
                Console.Error.WriteLine("Usage: <dbPath> <rootId> <rootSha256Hash> <rootBlake3Hash> <iterations> [initLockBlockedFile]")
                2
            else
                let dbPath = argv[0]
                let rootId = Guid.Parse(argv[1])
                let rootSha256Hash = argv[2]
                let rootBlake3Hash = argv[3]
                let iterations = Int32.Parse(argv[4])

                if argv.Length > 5 then reportFirstRefusedInitLock dbPath argv[5]

                run dbPath rootId rootSha256Hash rootBlake3Hash iterations
                |> fun task -> task.GetAwaiter().GetResult()

                0
        with
        | ex ->
            Console.Error.WriteLine(ex.ToString())
            1
