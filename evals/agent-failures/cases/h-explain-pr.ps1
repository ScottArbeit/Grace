# Holdout for clear writing. Real request.
@{
    Split  = 'holdout'
    Prompt = "Please explain pull request 1499. I don't understand why that simple code change in Orleans filter is necessary. Like, how is that giving a different result than just looking at repository ID? What was the bug that it was fixing?"
    Checks = @{}
    Judge  = @{ 'clear-writing' = 'The reader built Grace but has not followed this work. PASS only if the opening answers the question directly; one concrete sequence shows what a person did, what Grace did wrong, and what it does now; and terms are explained where they are needed. FAIL if the reader must decode compressed noun strings or guess who did what.' }
}
