namespace Grace.Operations.Tests

open Grace.Operations.Data.StorageByteTime
open NUnit.Framework
open System

/// Covers daily byte-time when a counter's stored times go backward. All data is synthetic and no database is used.
///
/// Ways the calculation can fail:
/// - It compares a change with the stored time before it, so a second consecutive reversal keeps a time that is too early.
/// - It orders changes by time or by arrival, so a release can come before the matching add and usage goes negative.
/// - It moves usage to the wrong side of midnight, or rounds away nanoseconds.
/// - It drops the changes before an opening, so a reversal just after the opening isn't adjusted.
/// - It keeps old adjusted times after a late change arrives.
/// - It treats a clock reversal as missing coverage, or hides missing coverage.
/// - It overflows `int64`, in the usage or in the size of a correction.
[<TestFixture>]
type StorageByteTimeTests() =
    let day = DateOnly(2026, 12, 15)
    let nextDay = day.AddDays 1

    /// Converts whole byte-seconds to the byte-nanoseconds the calculation returns.
    let byteSeconds (value: int64) = Known(bigint value * bigint 1_000_000_000L)

    /// Builds a row recorded at a UTC time of day.
    let change revision delta (date: DateOnly) hour minute second =
        let recordedAt = DateTimeOffset(date.Year, date.Month, date.Day, hour, minute, second, TimeSpan.Zero)
        { Revision = revision; LogicalBytesDelta = delta; RecordedAtSeconds = recordedAt.ToUnixTimeSeconds(); RecordedAtNanoseconds = 0 }

    /// Builds a counter whose opening is its state before its first change.
    let fromZero changes = { Opening = Some { AtRevision = 0L; RetainedBytes = 0L }; Changes = changes }

    let key = Guid.NewGuid(), "pool", "manifest"
    let zero = { AtRevision = 0L; RetainedBytes = 0L }
    let opening = Some(key, zero)

    /// An empty history cannot establish a new counter's opening or account for a missing pair of crossings.
    [<Test>]
    member _.ZeroRequiresAVerifiedOpeningAndCoverage() =
        let usage = reconcileDay day true key 40L zero
        Assert.That(usage opening [] [], Is.EqualTo(byteSeconds 0L))
        Assert.That(usage None [] [], Is.EqualTo(Unknown))
        Assert.That(reconcileDay day false key 40L zero opening [] [], Is.EqualTo(Unknown))

    /// A zero logical size cannot establish usage once the counter has advanced, even at a matching opening.
    [<Test>]
    member _.ZeroSizeIsKnownOnlyBeforeTheFirstRevision() =
        let usage = reconcileDay day true key 0L
        let advanced = { zero with AtRevision = 2L }
        Assert.That(usage zero opening [] [], Is.EqualTo(byteSeconds 0L))
        Assert.That(usage advanced opening [] [], Is.EqualTo(Unknown))
        Assert.That(usage advanced (Some(key, advanced)) [] [], Is.EqualTo(Unknown))

    /// The recorded release moves the pending add forward to noon. Each cycle retains 40 bytes for ten seconds.
    [<Test>]
    member _.ClockReversalAcrossTheOpeningPreservesBothCycles() =
        let recorded =
            [
                key, change 1L 40L day 11 59 50
                key, change 2L -40L day 12 0 0
            ]

        let pending =
            [
                change 3L 40L day 11 0 0
                change 4L -40L day 12 0 10
            ]

        let start = Some(key, { zero with AtRevision = 2L })
        let usage = reconcileDay day true key 40L { zero with AtRevision = 4L } start
        Assert.That(usage recorded pending, Is.EqualTo(byteSeconds 800L))

    /// A retry can appear in both sources. The release must keep its original time across a gap in reference revisions.
    [<Test>]
    member _.RecordedAndPendingCrossingsCountOnce() =
        let added = change 1L 40L day 12 0 0
        let released = change 4L -40L day 12 0 10
        let usage = reconcileDay day true key 40L { zero with AtRevision = 4L } opening
        Assert.That(usage [ key, added ] [ released; added ], Is.EqualTo(byteSeconds 400L))
        Assert.That(usage [ key, added ] [], Is.EqualTo(Unknown))
        Assert.That(usage [] [ released ], Is.EqualTo(Unknown))
        Assert.That(usage [] [], Is.EqualTo(Unknown))

    /// A matching balance cannot excuse a different counter, timestamp or delta for the same revision.
    [<Test>]
    member _.ConflictingEvidenceMakesTheDayUnknown() =
        let other = Guid.NewGuid(), "pool", "manifest"
        let repositoryId, pool, manifest = key
        let added = change 1L 40L day 12 0 0
        let usage = reconcileDay day true key 40L { AtRevision = 1L; RetainedBytes = 40L }
        Assert.That(usage (Some(other, zero)) [ key, added ] [], Is.EqualTo(Unknown))
        Assert.That(usage opening [ other, added ] [], Is.EqualTo(Unknown))

        Assert.That(
            usage
                opening
                [
                    (repositoryId, "other", manifest), added
                ]
                [],
            Is.EqualTo(Unknown)
        )

        Assert.That(usage opening [ (repositoryId, pool, "other"), added ] [], Is.EqualTo(Unknown))

        Assert.That(
            usage
                opening
                [ key, added ]
                [
                    { added with RecordedAtNanoseconds = 1 }
                ],
            Is.EqualTo(Unknown)
        )

        Assert.That(
            usage
                opening
                [ key, added ]
                [
                    { added with LogicalBytesDelta = 41L }
                ],
            Is.EqualTo(Unknown)
        )

    /// A verified retained balance carries forward even when no rows arrive during the day.
    [<Test>]
    member _.AnIdleCounterKeepsItsVerifiedBalance() =
        let retained = { AtRevision = 7L; RetainedBytes = 40L }
        let usage = reconcileDay day true key 40L retained (Some(key, retained))
        Assert.That(usage [] [], Is.EqualTo(byteSeconds 3_456_000L))
        Assert.That(usage [ key, change 7L -40L day 12 0 0 ] [], Is.EqualTo(Unknown))
        Assert.That(usage [] [ change 8L -40L day 12 0 0 ], Is.EqualTo(Unknown))

    /// References can advance the revision while bytes stay retained. SQL rows beyond the snapshot invalidate the day.
    [<Test>]
    member _.RetainedCounterCanAdvanceWithoutACrossingButSqlCannotLeadTheSnapshot() =
        let retained = { AtRevision = 7L; RetainedBytes = 40L }
        let usage = reconcileDay day true key 40L { retained with AtRevision = 9L } (Some(key, retained))

        let future =
            [
                key, change 10L -40L day 12 0 0
                key, change 11L 40L day 12 0 10
            ]

        Assert.That(usage [] [], Is.EqualTo(byteSeconds 3_456_000L))
        Assert.That(usage future [], Is.EqualTo(Unknown))

    /// Verifies the examples in Issue #1362, including an idle balance that carries forward and a verified zero.
    [<Test>]
    member _.OrdinaryDaysMatchTheIssueExamples() =
        let idle = { Opening = Some { AtRevision = 1L; RetainedBytes = 100L }; Changes = [] }

        let tenSeconds =
            fromZero [ change 1L 40L day 12 0 0
                       change 2L -40L day 12 0 10 ]

        Assert.That(calculateDay day true [ idle ], Is.EqualTo(byteSeconds 8_640_000L))
        Assert.That(calculateDay day true [ idle; tenSeconds ], Is.EqualTo(byteSeconds 8_640_400L))
        Assert.That(calculateDay nextDay true [ tenSeconds ], Is.EqualTo(byteSeconds 0L))

    /// Verifies that two reversals in a row both use the last adjusted time. Stored times alone give 200 byte-seconds, and
    /// comparing each change only with the stored time before it gives 600.
    [<Test>]
    member _.ConsecutiveReversalsUseThePrecedingAdjustedTime() =
        let counter =
            fromZero [ change 4L -40L day 12 0 10
                       change 2L -40L day 11 59 50
                       change 1L 40L day 12 0 0
                       change 3L 40L day 11 59 55 ]

        Assert.That(calculateDay day true [ counter ], Is.EqualTo(byteSeconds 400L))

        Assert.That(
            clockCorrections [ counter ],
            Is.EqualTo({ ChangeCount = 4; CorrectedCount = 2; TotalNanoseconds = bigint 15_000_000_000L; LargestNanoseconds = bigint 10_000_000_000L })
        )

    /// Verifies that a reversal in one counter doesn't move another counter's changes.
    [<Test>]
    member _.CountersAreAdjustedSeparately() =
        let ahead =
            fromZero [ change 1L 40L day 18 0 0
                       change 2L -40L day 18 0 10 ]

        let behind =
            fromZero [ change 3L 40L day 6 0 0
                       change 4L -40L day 6 0 10 ]

        Assert.That(calculateDay day true [ ahead; behind ], Is.EqualTo(byteSeconds 800L))

        Assert.That(
            (clockCorrections [ ahead; behind ])
                .CorrectedCount,
            Is.EqualTo(0)
        )

    /// Verifies that a change stored before midnight moves to the next day when the change before it took effect there.
    [<Test>]
    member _.ReversalAcrossMidnightCountsOnlyInTheAdjustedDay() =
        let counter =
            fromZero [ change 1L 40L day 23 59 50
                       change 2L -40L nextDay 0 0 10
                       change 3L 40L day 23 59 55
                       change 4L -40L nextDay 0 0 20 ]

        Assert.That(calculateDay day true [ counter ], Is.EqualTo(byteSeconds 400L))
        Assert.That(calculateDay nextDay true [ counter ], Is.EqualTo(byteSeconds 800L))

        let released =
            fromZero [ change 1L 40L nextDay 0 0 5
                       change 2L -40L day 23 59 55 ]

        Assert.That(calculateDay day true [ released ], Is.EqualTo(byteSeconds 0L))
        Assert.That(calculateDay nextDay true [ released ], Is.EqualTo(byteSeconds 0L))

    /// Verifies that midnight belongs to the day it starts and that the nanosecond before it counts in the day before.
    [<Test>]
    member _.MidnightKeepsNanosecondPrecision() =
        let atMidnight = fromZero [ change 1L 40L nextDay 0 0 0 ]
        let justBefore = fromZero [ { change 1L 40L day 23 59 59 with RecordedAtNanoseconds = 999_999_999 } ]

        Assert.That(calculateDay day true [ atMidnight ], Is.EqualTo(Known 0I))
        Assert.That(calculateDay day true [ justBefore ], Is.EqualTo(Known 40I))
        Assert.That(calculateDay nextDay true [ atMidnight ], Is.EqualTo(byteSeconds 3_456_000L))
        Assert.That(calculateDay nextDay true [ justBefore ], Is.EqualTo(byteSeconds 3_456_000L))

    /// Verifies that a late change alters the ones after it on the next run, and that delivery order doesn't affect the result.
    /// Revision 3 first moves by one hour and then by three. Starting the rerun from its first adjusted time would report two.
    [<Test>]
    member _.RerunAfterLateDeliveryStartsFromStoredTimes() =
        let late = change 2L -40L day 12 0 0
        let threeHours = bigint 10_800_000_000_000L

        let delivered =
            [
                change 1L 40L day 10 0 0
                change 3L 40L day 9 0 0
                change 4L -40L day 12 0 10
            ]

        Assert.That(calculateDay day false [ fromZero delivered ], Is.EqualTo(Unknown))

        Assert.That(
            (clockCorrections [ fromZero delivered ])
                .LargestNanoseconds,
            Is.EqualTo(bigint 3_600_000_000_000L)
        )

        for rows in
            [
                delivered @ [ late ]
                late :: List.rev delivered
            ] do
            Assert.That(calculateDay day true [ fromZero rows ], Is.EqualTo(byteSeconds 288_400L))

            Assert.That(
                clockCorrections [ fromZero rows ],
                Is.EqualTo({ ChangeCount = 4; CorrectedCount = 1; TotalNanoseconds = threeHours; LargestNanoseconds = threeHours })
            )

    /// Verifies that the day is the same whichever revision the opening was read at, including just before a reversal.
    [<Test>]
    member _.OpeningRevisionDoesNotChangeTheDay() =
        let changes =
            [
                change 1L 40L day 12 0 10
                change 2L -40L day 12 0 20
                change 3L 40L day 12 0 0
                change 4L -40L day 12 0 30
            ]

        for revision, bytes in
            [
                0L, 0L
                1L, 40L
                2L, 0L
                3L, 40L
                4L, 0L
            ] do
            let counter = { Opening = Some { AtRevision = revision; RetainedBytes = bytes }; Changes = changes }
            Assert.That(calculateDay day true [ counter ], Is.EqualTo(byteSeconds 800L), $"Opening at revision {revision}")

    /// Verifies that missing coverage makes the day unknown, that a reversal doesn't, and that corrections are reported for both.
    [<Test>]
    member _.OnlyMissingCoverageMakesADayUnknown() =
        let reversed =
            fromZero [ change 1L 40L day 12 0 0
                       change 2L -40L day 11 0 0 ]

        let noOpening = { reversed with Opening = None }

        Assert.That(calculateDay day true [ reversed ], Is.EqualTo(byteSeconds 0L))
        Assert.That(calculateDay day false [ reversed ], Is.EqualTo(Unknown))
        Assert.That(calculateDay day true [ reversed; noOpening ], Is.EqualTo(Unknown))
        Assert.That((clockCorrections [ noOpening ]).CorrectedCount, Is.EqualTo(1))

    /// Verifies exact totals and correction sizes beyond `int64`, with times almost 10,000 years apart.
    [<Test>]
    member _.ExtremeSizesAndTimesDoNotOverflow() =
        let earliest = { Revision = 1L; LogicalBytesDelta = Int64.MaxValue; RecordedAtSeconds = -62_135_596_800L; RecordedAtNanoseconds = 0 }
        let latest = { earliest with RecordedAtSeconds = 253_402_300_799L; RecordedAtNanoseconds = 999_999_999 }
        let largest = fromZero [ earliest ]

        Assert.That(calculateDay day true [ largest; largest; largest ], Is.EqualTo(Known 2390698031952757889174400000000000I))

        let reversed =
            fromZero [ latest
                       { earliest with Revision = 2L; LogicalBytesDelta = -Int64.MaxValue } ]

        Assert.That(calculateDay day true [ reversed ], Is.EqualTo(Known 0I))
        Assert.That((clockCorrections [ reversed ]).LargestNanoseconds, Is.EqualTo(315537897599999999999I))

    /// Verifies that a repeated Revision fails instead of counting a change twice.
    [<Test>]
    member _.RepeatedRevisionIsRejected() =
        let row = change 1L 40L day 12 0 0

        Assert.Throws<ArgumentException> (fun () ->
            calculateDay day true [ fromZero [ row; row ] ]
            |> ignore)
        |> ignore
