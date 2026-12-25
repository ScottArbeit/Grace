namespace Grace.Types.Tests

open Grace.Shared
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types.Common
open NodaTime
open NUnit.Framework
open System
open System.Globalization

/// Covers the exact text of shared error messages, relative times and timestamps (#1789).
[<TestFixture>]
type TextFormattingSharedTests() =

    /// The relative time printed for a culture, for an Instant that is `age` old.
    let agoIn (cultureName: string) (age: Duration) =
        Resources.Text.ago
            (CultureInfo
                .GetCultureInfo(
                    cultureName
                )
                .TwoLetterISOLanguageName)
            (getCurrentInstant().Minus age)

    /// The invalid-policy message names both real policies in full.
    [<Test>]
    member _.``the conflict resolution policy error lists every valid value in full``() =
        Assert.That(
            RepositoryError.getErrorMessage RepositoryError.InvalidConflictResolutionPolicy,
            Is.EqualTo "The Conflict Resolution Policy provided is not a valid value. Valid values: NoConflicts, ConflictsAllowed."
        )

    /// Each age sits well inside its range, so the time the test takes can't change the answer.
    [<TestCase("ja-JP", 0.0, "1 秒前")>]
    [<TestCase("ja-JP", 330.0, "5 分前")>]
    [<TestCase("ja-JP", 9000.0, "2 時間前")>]
    [<TestCase("ja-JP", 97200000.0, "3 年前")>]
    [<TestCase("hu-HU", 330.0, "5 perce")>]
    [<TestCase("hu-HU", 9000.0, "2 órája")>]
    [<TestCase("hu-HU", 97200000.0, "3 éve")>]
    [<TestCase("en-US", 330.0, "5 minutes ago")>]
    member _.``a relative time is printed in the culture's language``(cultureName: string, ageInSeconds: float, expected: string) =
        Assert.That(agoIn cultureName (Duration.FromSeconds ageInSeconds), Is.EqualTo expected)

    /// Every timestamp has a decimal point and seven digits. Digits finer than a tick are dropped.
    [<TestCase(0L, "2019-06-15T13:45:30.0000000Z")>]
    [<TestCase(100L, "2019-06-15T13:45:30.0000001Z")>]
    [<TestCase(500_000_000L, "2019-06-15T13:45:30.5000000Z")>]
    [<TestCase(904_083_300L, "2019-06-15T13:45:30.9040833Z")>]
    [<TestCase(999_999_900L, "2019-06-15T13:45:30.9999999Z")>]
    [<TestCase(999_999_999L, "2019-06-15T13:45:30.9999999Z")>]
    member _.``an extended timestamp always has seven fractional digits``(nanoseconds: int64, expected: string) =
        let instant =
            Instant
                .FromUtc(2019, 6, 15, 13, 45, 30)
                .PlusNanoseconds nanoseconds

        Assert.That(formatInstantExtended instant, Is.EqualTo expected)

    /// A whole-second EventTime, which every hidden-or-missing 404 carries, prints as a well-formed timestamp.
    [<Test>]
    member _.``a GraceError on a whole second prints a well-formed EventTime``() =
        let error = { GraceError.Create "message" "text-formatting-1789" with EventTime = Instant.FromUtc(2019, 6, 15, 13, 45, 30) }

        Assert.That(error.ToString(), Does.Contain $"EventTime: 2019-06-15T13:45:30.0000000Z{Environment.NewLine}")
