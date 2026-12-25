namespace Grace.Shared

open Grace.Types.Common
open System
open System.IO
open System.IO.Compression

/// Contains manifest eligibility helpers.
module ManifestEligibility =
    /// Normalizes normalized scan bytes.
    let private normalizedScanBytes (policy: ManifestEligibilityPolicy) contentLength = Math.Min(Math.Max(policy.BinaryScanBytes, 0), contentLength)

    /// Detects binary content by scanning only the configured prefix for a NUL byte.
    let detectBinaryContent (policy: ManifestEligibilityPolicy) (content: byte array) =
        ArgumentNullException.ThrowIfNull(content)

        let bytesToScan = normalizedScanBytes policy content.Length
        let mutable isBinary = false
        let mutable index = 0

        while index < bytesToScan && not isBinary do
            if content[index] = 0uy then isBinary <- true

            index <- index + 1

        isBinary

    /// Compresses content with Grace's gzip settings and returns the byte count, stopping once at least `limit` bytes are
    /// written. A result below `limit` is the exact compressed size.
    let private gzipSizeUpTo (limit: int64) (content: byte array) =
        use compressed = new MemoryStream()

        do
            use gzipStream = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen = true)
            let mutable offset = 0

            while offset < content.Length
                  && compressed.Length < limit do
                let count = Math.Min(64 * 1024, content.Length - offset)
                gzipStream.Write(content, offset, count)
                offset <- offset + count

        compressed.Length

    /// Returns the byte count produced by Grace's gzip settings for text content.
    let getGraceGzipCompressedSize (content: byte array) =
        ArgumentNullException.ThrowIfNull(content)

        gzipSizeUpTo Int64.MaxValue content

    /// Returns a size that gzip output for `contentLength` bytes cannot exceed. Gzip can make content larger: Deflate's
    /// fixed codes spend up to 9 bits on a literal byte, plus block and gzip headers. A quarter more plus 64 bytes covers that.
    let private maximumGzipSize (contentLength: int) =
        let length = int64 contentLength
        length + length / 4L + 64L

    /// Evaluates whether content should remain whole-file content or be stored through a file manifest.
    let evaluateContentReferenceType (policy: ManifestEligibilityPolicy) (content: byte array) =
        ArgumentNullException.ThrowIfNull(content)

        let reachesThreshold =
            if detectBinaryContent policy content then
                int64 content.Length >= policy.ThresholdBytes
            else
                maximumGzipSize content.Length
                >= policy.ThresholdBytes
                && gzipSizeUpTo policy.ThresholdBytes content
                   >= policy.ThresholdBytes

        if reachesThreshold then
            FileContentReferenceType.FileManifest
        else
            FileContentReferenceType.WholeFileContent
