namespace Grace.CLI.Tests

open Grace.CLI.Command
open NUnit.Framework
open System
open System.IO
open System.Text

/// #1134: keeps two questions apart. Durable name identity (Grace's pinned rule) decides whether two names are one
/// Library name; local representability (what the Windows filesystem treats as one path) decides whether two files can
/// sit side by side. Each test labels its identity assertions and its local path assertions. Local publication uses
/// sync's own publishAtomic in a fresh temporary folder that the test owns and removes.
[<NonParallelizable>]
module LibraryNameCollisionTests =

    /// One owned temporary Library folder and a same-volume staging folder for publication.
    type private Folder = { Root: string; Library: string; Staging: string }

    /// Creates a fresh owned folder, or ignores the test away from the Windows filesystem it describes.
    let private folder () =
        if not (OperatingSystem.IsWindows()) then
            Assert.Ignore("Windows filesystem contract.")

        let root = Path.Combine(Path.GetTempPath(), $"grace-name-collision-{Guid.NewGuid():N}")

        let library =
            Directory
                .CreateDirectory(
                    Path.Combine(root, "Library")
                )
                .FullName

        let staging =
            Directory
                .CreateDirectory(
                    Path.Combine(root, "staging")
                )
                .FullName

        { Root = root; Library = library; Staging = staging }

    /// Publishes bytes to a Library file that sync expects to be absent, as sync does for an incoming new file.
    let private publishNew (folder: Folder) (name: string) (bytes: byte array) =
        let staged = Path.Combine(folder.Staging, $"{Guid.NewGuid():N}.tmp")
        LibraryFilesystem.publishAtomic ignore (Guid.NewGuid()) staged (Path.Combine(folder.Library, name)) None bytes folder.Root

    /// Lists the file names in the Library folder exactly as the filesystem spells them.
    let private entries (folder: Folder) =
        Directory.GetFileSystemEntries(folder.Library)
        |> Array.map Path.GetFileName
        |> Array.sortWith (fun left right -> String.CompareOrdinal(left, right))

    /// Reads one file by its exact name.
    let private bytesOf (folder: Folder) (name: string) = File.ReadAllBytes(Path.Combine(folder.Library, name))

    /// S and ſ (U+017F) are two Library names and two Windows files, so both items publish side by side with their own
    /// bytes. Nothing is replaced or renamed.
    [<Test>]
    let ``names the rule keeps apart are two files with their own bytes`` () =
        let folder = folder ()

        try
            let upper = Encoding.UTF8.GetBytes("bytes of S")
            let longS = Encoding.UTF8.GetBytes("bytes of long s")

            // Durable identity: two names.
            Assert.That(Grace.Shared.Validation.Library.sameNameIdentity "S" "ſ", Is.False)

            publishNew folder "S" upper
            publishNew folder "ſ" longS

            // Local path checks: two files, each with its own bytes, under their own spellings.
            Assert.Multiple(
                Action (fun () ->
                    Assert.That(entries folder, Is.EqualTo([| "S"; "ſ" |]))
                    Assert.That(bytesOf folder "S", Is.EqualTo(upper))
                    Assert.That(bytesOf folder "ſ", Is.EqualTo(longS)))
            )
        finally
            Directory.Delete(folder.Root, true)

    /// A destination collision: the incoming item's path is already taken by a local file the filesystem treats as the
    /// same path. Publication refuses instead of replacing it, keeps the local file and its bytes, and creates no renamed
    /// or conflict copy; the incoming item stays on the server for sync to retry.
    [<Test>]
    let ``a destination collision keeps the local file, replaces nothing and renames nothing`` () =
        let folder = folder ()

        try
            let local = Encoding.UTF8.GetBytes("a local file nobody has synced")
            let incoming = Encoding.UTF8.GetBytes("bytes of the incoming item")
            File.WriteAllBytes(Path.Combine(folder.Library, "photos"), local)

            // Durable identity: one name, so this is a collision on the item's own path, not a second Library name.
            Assert.That(Grace.Shared.Validation.Library.sameNameIdentity "photos" "Photos", Is.True)

            let failure = Assert.Throws<InvalidOperationException>(fun () -> publishNew folder "Photos" incoming)

            // Local path checks: the local file is untouched, nothing else appeared, and staging holds nothing.
            Assert.Multiple(
                Action (fun () ->
                    Assert.That(failure.Message, Does.Contain("Library target"))
                    Assert.That(entries folder, Is.EqualTo([| "photos" |]))
                    Assert.That(bytesOf folder "photos", Is.EqualTo(local))
                    Assert.That(Directory.GetFileSystemEntries(folder.Staging), Is.Empty))
            )
        finally
            Directory.Delete(folder.Root, true)

    /// Representability is separate from identity. The rule calls Garay capital A (U+10D50) and small a (U+10D70) one
    /// Library name, but Windows keeps them as two files, so publishing one never touches the other's bytes.
    [<Test>]
    let ``names the rule joins can still be two local files that keep their bytes`` () =
        let folder = folder ()

        try
            let capital = Char.ConvertFromUtf32(0x10D50)
            let small = Char.ConvertFromUtf32(0x10D70)
            let localBytes = Encoding.UTF8.GetBytes("a local file under the small letter")
            let incoming = Encoding.UTF8.GetBytes("the incoming item under the capital letter")
            File.WriteAllBytes(Path.Combine(folder.Library, small), localBytes)

            // Durable identity: one name.
            Assert.That(Grace.Shared.Validation.Library.sameNameIdentity capital small, Is.True)

            publishNew folder capital incoming

            // Local path checks: two files, neither replaced nor renamed.
            Assert.Multiple(
                Action (fun () ->
                    Assert.That(entries folder, Is.EquivalentTo([| capital; small |]))
                    Assert.That(bytesOf folder small, Is.EqualTo(localBytes))
                    Assert.That(bytesOf folder capital, Is.EqualTo(incoming)))
            )
        finally
            Directory.Delete(folder.Root, true)
