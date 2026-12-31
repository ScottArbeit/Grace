namespace Grace.CLI.Tests

open Grace.CLI.Command
open Grace.Types.Common
open Grace.Types.Reference
open NUnit.Framework
open System
open System.CommandLine
open System.IO
open System.Text
open System.Threading

/// Test the registered parser and local comparison without starting Grace or reading a profile.
module FileDiffTests =
    let private repository = Guid.NewGuid()
    let private branch = Guid.NewGuid()
    let private first = Guid.NewGuid()
    let private second = Guid.NewGuid()

    /// Supply only synthetic command arguments.
    let private parse extra = Diff.Build.Parse($"file --path docs/a.txt --from-reference-id {first} --to-reference-id {second} {extra}")

    [<Test>]
    let ``file keeps caller order and routes each side independently`` () =
        let parsed = parse $"--from-branch-name FeAtUrE --to-branch-id {branch} --to-branch-name main"
        Assert.That(parsed.Errors, Is.Empty)
        let path, oldSide, newSide = LocalFileDiff.selectors parsed (Guid.NewGuid())
        Assert.That(path, Is.EqualTo("docs/a.txt"))
        Assert.That(oldSide.ReferenceId, Is.EqualTo(first))
        Assert.That(oldSide.BranchId, Is.EqualTo(Guid.Empty))
        Assert.That(oldSide.BranchName, Is.EqualTo("FeAtUrE"))
        Assert.That(newSide.ReferenceId, Is.EqualTo(second))
        Assert.That(newSide.BranchId, Is.EqualTo(branch))
        Assert.That(newSide.BranchName, Is.EqualTo("main"))

    [<Test>]
    let ``required references and explicit empty IDs cannot fall back to latest`` () =
        Assert.That(Diff.Build.Parse("file --path a").Errors, Is.Not.Empty)
        Assert.That(Diff.Build.Parse("file --path a --from-reference-id invalid --to-reference-id invalid").Errors, Is.Not.Empty)
        let _, left, right = LocalFileDiff.selectors (parse "") branch
        Assert.That(left.BranchId, Is.EqualTo(branch))
        Assert.That(right.BranchId, Is.EqualTo(branch))

        Assert.Throws<InvalidOperationException>(fun () -> LocalFileDiff.selectors (parse $"--to-branch-id {Guid.Empty}") branch |> ignore)
        |> ignore

    [<Test>]
    let ``case insensitive names must still agree with the exact Branch Repository and Reference`` () =
        let _, side, _ = LocalFileDiff.selectors (parse $"--from-branch-id {branch} --from-branch-name MAIN") branch
        let boundary = { ReferenceMaterializationBoundaryDto.Default with RepositoryId = repository; BranchId = branch; EventCursor = "cursor" }
        let read: ConnectReadDto = { BranchName = "Main"; ReferenceId = first; Boundary = boundary; Filtered = true; RelativeDirectories = [||]; Files = [||] }

        Assert.That(LocalFileDiff.matches repository side read, Is.True)

        for other in
            [
                { read with ReferenceId = second }
                { read with BranchName = "another" }
                { read with Boundary = { boundary with BranchId = Guid.NewGuid() } }
                { read with Boundary = { boundary with RepositoryId = Guid.NewGuid() } }
                { read with Boundary = { boundary with EventCursor = "" } }
            ] do
            Assert.That(LocalFileDiff.matches repository side other, Is.False)

    [<Test>]
    let ``a Rebase may materialize a parent but cannot change the selected Reference Branch`` () =
        let root = Guid.NewGuid()
        let boundary = { ReferenceMaterializationBoundaryDto.Default with RepositoryId = repository; BranchId = branch; DirectoryId = root }
        let read: ConnectReadDto = { BranchName = "Main"; ReferenceId = first; Boundary = boundary; Filtered = false; RelativeDirectories = [||]; Files = [||] }
        let reference = { ReferenceDto.Default with RepositoryId = repository; BranchId = branch; ReferenceId = first; DirectoryId = root }
        Assert.That(LocalFileDiff.sameReference read reference, Is.True)

        for other in
            [
                ReferenceDto.Default
                { reference with BranchId = Guid.NewGuid() }
                { reference with ReferenceId = second }
                { reference with DirectoryId = Guid.NewGuid() }
                { reference with DeletedAt = Some reference.CreatedAt }
            ] do
            Assert.That(LocalFileDiff.sameReference read other, Is.False)

    [<Test>]
    let ``missing and duplicate paths cannot select another file`` () =
        let file = FileVersion(RelativePath = "docs/a.txt", Sha256Hash = String('a', 64), Blake3Hash = String('b', 64))
        Assert.That(LocalFileDiff.exactFile file.RelativePath [ file ], Is.SameAs(file))

        for files in [ []; [ file; file ]; [ FileVersion(RelativePath = "other") ] ] do
            Assert.Throws<InvalidOperationException>(fun () -> LocalFileDiff.exactFile file.RelativePath files |> ignore)
            |> ignore

    [<Test>]
    let ``same length corruption and either wrong hash fail verification`` () =
        task {
            use bytes = new MemoryStream(Encoding.UTF8.GetBytes("abc"))

            let file =
                FileVersion(
                    Size = 3L,
                    Sha256Hash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
                    Blake3Hash = "6437b3ac38465133ffb63b75273a8db548c558465d79db03fd359c6cd5bd9d85"
                )

            let! valid = LocalFileDiff.verified file bytes
            Assert.That(valid, Is.True)
            Assert.That(bytes.Position, Is.Zero)
            use other = new MemoryStream(Encoding.UTF8.GetBytes("abd"))
            let! corrupt = LocalFileDiff.verified file other
            Assert.That(corrupt, Is.False)
            let sha = file.Sha256Hash
            file.Sha256Hash <- String('0', 64)
            let! badSha = LocalFileDiff.verified file bytes
            Assert.That(badSha, Is.False)
            file.Sha256Hash <- sha
            file.Blake3Hash <- String('0', 64)
            let! badBlake = LocalFileDiff.verified file bytes
            Assert.That(badBlake, Is.False)
        }

    [<Test>]
    let ``DiffPlex ignores surrounding whitespace and keeps case and caller direction`` () =
        task {
            use before = new MemoryStream(Encoding.UTF8.GetBytes("  same\nA"))
            use after = new MemoryStream(Encoding.UTF8.GetBytes("same\na"))
            let! result = LocalFileDiff.smallDiff (FileVersion()) (FileVersion()) before after
            let lines = result.InlineDiff[0]
            Assert.That(lines.Length, Is.EqualTo(3))
            Assert.That(lines[1].Text, Is.EqualTo("A"))
            Assert.That(lines[2].Text, Is.EqualTo("a"))
            let oldSection = result.SideBySideOld[0]
            let newSection = result.SideBySideNew[0]
            Assert.That(oldSection[1].Position.Value, Is.EqualTo(2))
            Assert.That(newSection[1].Position.Value, Is.EqualTo(2))
        }

    [<Test>]
    let ``bounded pages reconstruct CRLF empty lines Unicode and unequal tails`` () =
        let prefix = String.replicate 8 "same\n"
        let longLine = String('x', 4095) + "😀tail"
        let before = prefix + longLine + "\r\n\rend"
        let after = prefix + "short\n\nend\nextra"
        use left = new StringReader(before)
        use right = new StringReader(after)
        let pages = LocalFileDiff.pages left right CancellationToken.None |> Seq.toArray
        Assert.That(pages.Length, Is.GreaterThan(1))
        let oldText, newText = StringBuilder(), StringBuilder()

        for page in pages do
            Assert.That(page.Length, Is.LessThanOrEqualTo(8))

            for oldPart, newPart in page do
                for part, output in [ oldPart, oldText; newPart, newText ] do
                    match part with
                    | None -> ()
                    | Some fragment ->
                        Assert.That(fragment.Text.Length, Is.LessThanOrEqualTo(4096))
                        Assert.That(fragment.Text |> Seq.tryLast |> Option.exists Char.IsHighSurrogate, Is.False)
                        output.Append(fragment.Text).Append(fragment.Ending) |> ignore

        Assert.That(oldText.ToString(), Is.EqualTo(before))
        Assert.That(newText.ToString(), Is.EqualTo(after))
        let lastOld, lastNew = pages |> Array.last |> Array.last
        Assert.That(lastOld.IsNone, Is.True)
        Assert.That(lastNew.Value.Line, Is.EqualTo(12L))
        Assert.That(lastNew.Value.Offset, Is.Zero)

    [<Test>]
    let ``cancellation stops before the next page`` () =
        use token = new CancellationTokenSource()
        use left = new StringReader(String.replicate 9 "line\n")
        use right = new StringReader("")
        use pages = (LocalFileDiff.pages left right token.Token).GetEnumerator()
        Assert.That(pages.MoveNext(), Is.True)
        token.Cancel()

        Assert.Throws<OperationCanceledException>(fun () -> pages.MoveNext() |> ignore)
        |> ignore
