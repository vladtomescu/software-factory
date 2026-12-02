using Factory.Engine.Jobs;
using Xunit;

namespace Factory.Engine.Tests;

public class JobStateMachineTests
{
    private const string Sonnet = "sonnet";
    private const string Opus = "opus";
    private const string Worktree = "W:/work/job-1";
    private const string Target = "main";
    private const string ChangeUrl = "https://host.test/change/1";

    private static readonly JobRecord NewJob = new()
    {
        Id = "job-1",
        TicketId = "ticket-1",
        TicketUrl = "https://tracker.test/ticket-1",
    };

    private static readonly JobRecord BuiltJob = NewJob with { Round = 1, RoutedBuilderModel = Sonnet };

    /// <summary>Every state the matrix tries, by name.</summary>
    private static readonly Dictionary<string, JobRecord> States = new()
    {
        ["Queue"] = NewJob,
        ["Spec"] = NewJob with { Station = Station.Spec },
        ["Build"] = BuiltJob with { Station = Station.Build },
        ["Verify"] = BuiltJob with { Station = Station.Verify },
        ["Review"] = BuiltJob with { Station = Station.Review },
        ["You"] = BuiltJob with { Station = Station.You },
        ["Deliver"] = BuiltJob with { Station = Station.Deliver },
        ["DeliverOpenChange"] = BuiltJob with { Station = Station.Deliver, ChangeUrl = "https://host.test/change/1", ChangeNextStep = "Merge it" },
        ["DeliverOpenChange/Environment"] = BuiltJob with { Station = Station.Deliver, ChangeUrl = "https://host.test/change/1", ChangeNextStep = "Merge it", ParkedFor = ParkReason.Environment },
        ["DeliverMergeSent"] = BuiltJob with { Station = Station.Deliver, ChangeUrl = "https://host.test/change/1", ChangeNextStep = "Merge it", MergeSentAt = DateTimeOffset.UnixEpoch },
        ["Merged"] = BuiltJob with { Station = Station.Merged },
        ["Rejected"] = BuiltJob with { Station = Station.You, IsRejected = true },
        ["Queue/Blocker"] = NewJob with { ParkedFor = ParkReason.Blocker },
        ["Queue/Environment"] = NewJob with { ParkedFor = ParkReason.Environment },
        ["Spec/Question"] = NewJob with { Station = Station.Spec, ParkedFor = ParkReason.Question },
        ["Spec/UsageLimit"] = NewJob with { Station = Station.Spec, ParkedFor = ParkReason.UsageLimit },
        ["Spec/Environment"] = NewJob with { Station = Station.Spec, ParkedFor = ParkReason.Environment },
        ["Build/Question"] = BuiltJob with { Station = Station.Build, ParkedFor = ParkReason.Question },
        ["Build/Command"] = BuiltJob with { Station = Station.Build, ParkedFor = ParkReason.Command },
        ["Build/UsageLimit"] = BuiltJob with { Station = Station.Build, ParkedFor = ParkReason.UsageLimit },
        ["Build/Environment"] = BuiltJob with { Station = Station.Build, ParkedFor = ParkReason.Environment },
        ["Verify/UsageLimit"] = BuiltJob with { Station = Station.Verify, ParkedFor = ParkReason.UsageLimit },
        ["Verify/Environment"] = BuiltJob with { Station = Station.Verify, ParkedFor = ParkReason.Environment },
        ["Review/UsageLimit"] = BuiltJob with { Station = Station.Review, ParkedFor = ParkReason.UsageLimit },
        ["Review/Environment"] = BuiltJob with { Station = Station.Review, ParkedFor = ParkReason.Environment },
        ["Deliver/Environment"] = BuiltJob with { Station = Station.Deliver, ParkedFor = ParkReason.Environment },
        ["DeliverPending"] = BuiltJob with { Station = Station.Deliver, IsDeliveryPending = true },
        ["DeliverPendingOpenChange"] = BuiltJob with { Station = Station.Deliver, IsDeliveryPending = true, ChangeUrl = ChangeUrl },
        ["BuildOpenChange"] = BuiltJob with { Station = Station.Build, ChangeUrl = ChangeUrl },
        ["BuildOpenChange/Question"] = BuiltJob with { Station = Station.Build, ChangeUrl = ChangeUrl, ParkedFor = ParkReason.Question },
        ["VerifyOpenChange/Environment"] = BuiltJob with { Station = Station.Verify, ChangeUrl = ChangeUrl, ParkedFor = ParkReason.Environment },
        ["ReviewOpenChange"] = BuiltJob with { Station = Station.Review, ChangeUrl = ChangeUrl },
        ["YouOpenChange"] = BuiltJob with { Station = Station.You, ChangeUrl = ChangeUrl },
        ["YouKeptLocal"] = BuiltJob with { Station = Station.You, IsKeptLocal = true },
        ["YouOpenChangeKeptLocal"] = BuiltJob with { Station = Station.You, ChangeUrl = ChangeUrl, IsKeptLocal = true },
        ["RejectedOpenChange"] = BuiltJob with { Station = Station.You, ChangeUrl = ChangeUrl, IsRejected = true },
        ["MergedOpenChange"] = BuiltJob with { Station = Station.Merged, ChangeUrl = ChangeUrl },
        ["MergedReleased"] = BuiltJob with { Station = Station.Merged, ChangeUrl = ChangeUrl, IsReleased = true },
    };

    /// <summary>Every move the matrix tries, by name. A park counts once per reason, because each reason has its own legal stations.</summary>
    private static readonly Dictionary<string, JobMove> Moves = new()
    {
        ["Start"] = new JobMove.Start(Worktree, Target),
        ["SpecReady"] = new JobMove.SpecReady(Sonnet, JobRisk.Medium),
        ["BuildReady"] = new JobMove.BuildReady(),
        ["VerifyPassed"] = new JobMove.VerifyPassed(),
        ["ReviewPassed"] = new JobMove.ReviewPassed(),
        ["FailRound"] = new JobMove.FailRound("failed"),
        ["Post"] = new JobMove.Post(),
        ["Feedback"] = new JobMove.Feedback(),
        ["Reject"] = new JobMove.Reject(),
        ["KeepLocal"] = new JobMove.KeepLocal(),
        ["AllowProtectedPaths"] = new JobMove.AllowProtectedPaths(["Directory.Packages.props"]),
        ["BackToReview"] = new JobMove.BackToReview(),
        ["Retry"] = new JobMove.Retry(),
        ["Resync"] = new JobMove.Resync(),
        ["BranchTaken"] = new JobMove.BranchTaken("taken"),
        ["ChangeOpened"] = new JobMove.ChangeOpened("https://host.test/change/1", "Merge it"),
        ["MergeSent"] = new JobMove.MergeSent(DateTimeOffset.UnixEpoch),
        ["MergeUnconfirmed"] = new JobMove.MergeUnconfirmed("still open"),
        ["ChangeMerged"] = new JobMove.ChangeMerged(),
        ["ChangeClosed"] = new JobMove.ChangeClosed("closed"),
        ["Released"] = new JobMove.Released(),
        ["Park:Blocker"] = new JobMove.Park(ParkReason.Blocker, "waits"),
        ["Park:Question"] = new JobMove.Park(ParkReason.Question, "waits"),
        ["Park:Command"] = new JobMove.Park(ParkReason.Command, "waits"),
        ["Park:UsageLimit"] = new JobMove.Park(ParkReason.UsageLimit, "waits"),
        ["Park:Environment"] = new JobMove.Park(ParkReason.Environment, "waits"),
        ["BlockersDone"] = new JobMove.BlockersDone(),
        ["RunNext"] = new JobMove.RunNext(DateTimeOffset.UnixEpoch),
        ["Answer"] = new JobMove.Answer(),
        ["TryAgain"] = new JobMove.TryAgain(),
    };

    /// <summary>The whole legal table, written out apart from the code: any pair missing here must be refused.</summary>
    private static readonly Dictionary<(string State, string Move), (Station Station, ParkReason? ParkedFor, bool IsRejected)> LegalMoves = new()
    {
        [("Queue", "Start")] = (Station.Spec, null, false),
        [("Queue", "Park:Blocker")] = (Station.Queue, ParkReason.Blocker, false),
        [("Queue", "Park:Environment")] = (Station.Queue, ParkReason.Environment, false),

        [("Spec", "SpecReady")] = (Station.Build, null, false),
        [("Spec", "FailRound")] = (Station.Spec, null, false),
        [("Spec", "Park:Question")] = (Station.Spec, ParkReason.Question, false),
        [("Spec", "Park:UsageLimit")] = (Station.Spec, ParkReason.UsageLimit, false),
        [("Spec", "Park:Environment")] = (Station.Spec, ParkReason.Environment, false),

        [("Build", "BuildReady")] = (Station.Verify, null, false),
        [("Build", "FailRound")] = (Station.Build, null, false),
        [("Build", "Park:Question")] = (Station.Build, ParkReason.Question, false),
        [("Build", "Park:Command")] = (Station.Build, ParkReason.Command, false),
        [("Build", "Park:UsageLimit")] = (Station.Build, ParkReason.UsageLimit, false),
        [("Build", "Park:Environment")] = (Station.Build, ParkReason.Environment, false),

        [("Verify", "VerifyPassed")] = (Station.Review, null, false),
        [("Verify", "FailRound")] = (Station.Build, null, false),
        [("Verify", "Park:UsageLimit")] = (Station.Verify, ParkReason.UsageLimit, false),
        [("Verify", "Park:Environment")] = (Station.Verify, ParkReason.Environment, false),

        [("Review", "ReviewPassed")] = (Station.You, null, false),
        [("Review", "FailRound")] = (Station.Build, null, false),
        [("Review", "Park:UsageLimit")] = (Station.Review, ParkReason.UsageLimit, false),
        [("Review", "Park:Environment")] = (Station.Review, ParkReason.Environment, false),

        [("You", "Post")] = (Station.Deliver, null, false),
        [("You", "Feedback")] = (Station.Build, null, false),
        [("You", "Reject")] = (Station.You, null, true),
        [("You", "KeepLocal")] = (Station.You, null, false),
        [("You", "AllowProtectedPaths")] = (Station.You, null, false),

        [("YouKeptLocal", "AllowProtectedPaths")] = (Station.You, null, false),
        [("YouKeptLocal", "BackToReview")] = (Station.You, null, false),
        [("YouKeptLocal", "Post")] = (Station.Deliver, null, false),
        [("YouKeptLocal", "Reject")] = (Station.You, null, true),

        [("YouOpenChangeKeptLocal", "AllowProtectedPaths")] = (Station.You, null, false),
        [("YouOpenChangeKeptLocal", "BackToReview")] = (Station.You, null, false),
        [("YouOpenChangeKeptLocal", "Post")] = (Station.Deliver, null, false),
        [("YouOpenChangeKeptLocal", "ChangeMerged")] = (Station.Merged, null, false),
        [("YouOpenChangeKeptLocal", "ChangeClosed")] = (Station.You, null, false),

        [("Deliver", "ChangeOpened")] = (Station.Deliver, null, false),
        [("Deliver", "FailRound")] = (Station.Build, null, false),
        [("Deliver", "Park:Environment")] = (Station.Deliver, ParkReason.Environment, false),
        [("Deliver", "Feedback")] = (Station.Build, null, false),

        [("DeliverOpenChange", "ChangeOpened")] = (Station.Deliver, null, false),
        [("DeliverOpenChange", "FailRound")] = (Station.Build, null, false),
        [("DeliverOpenChange", "Park:Environment")] = (Station.Deliver, ParkReason.Environment, false),
        [("DeliverOpenChange", "ChangeMerged")] = (Station.Merged, null, false),
        [("DeliverOpenChange", "ChangeClosed")] = (Station.You, null, false),
        [("DeliverOpenChange", "Resync")] = (Station.Deliver, null, false),
        [("DeliverOpenChange", "Feedback")] = (Station.Build, null, false),
        [("DeliverOpenChange", "MergeSent")] = (Station.Deliver, null, false),
        [("DeliverOpenChange", "BranchTaken")] = (Station.You, null, false),

        [("DeliverMergeSent", "MergeUnconfirmed")] = (Station.Deliver, null, false),
        [("DeliverMergeSent", "ChangeOpened")] = (Station.Deliver, null, false),
        [("DeliverMergeSent", "FailRound")] = (Station.Build, null, false),
        [("DeliverMergeSent", "Park:Environment")] = (Station.Deliver, ParkReason.Environment, false),
        [("DeliverMergeSent", "ChangeMerged")] = (Station.Merged, null, false),
        [("DeliverMergeSent", "ChangeClosed")] = (Station.You, null, false),

        [("DeliverOpenChange/Environment", "ChangeMerged")] = (Station.Merged, null, false),
        [("DeliverOpenChange/Environment", "ChangeClosed")] = (Station.You, null, false),
        [("DeliverOpenChange/Environment", "TryAgain")] = (Station.Deliver, null, false),

        [("DeliverPending", "ChangeOpened")] = (Station.Deliver, null, false),
        [("DeliverPending", "FailRound")] = (Station.Build, null, false),
        [("DeliverPending", "Park:Environment")] = (Station.Deliver, ParkReason.Environment, false),

        [("DeliverPendingOpenChange", "ChangeOpened")] = (Station.Deliver, null, false),
        [("DeliverPendingOpenChange", "FailRound")] = (Station.Build, null, false),
        [("DeliverPendingOpenChange", "Park:Environment")] = (Station.Deliver, ParkReason.Environment, false),
        [("DeliverPendingOpenChange", "ChangeMerged")] = (Station.Merged, null, false),
        [("DeliverPendingOpenChange", "ChangeClosed")] = (Station.You, null, false),

        [("BuildOpenChange", "BuildReady")] = (Station.Verify, null, false),
        [("BuildOpenChange", "FailRound")] = (Station.Build, null, false),
        [("BuildOpenChange", "Park:Question")] = (Station.Build, ParkReason.Question, false),
        [("BuildOpenChange", "Park:Command")] = (Station.Build, ParkReason.Command, false),
        [("BuildOpenChange", "Park:UsageLimit")] = (Station.Build, ParkReason.UsageLimit, false),
        [("BuildOpenChange", "Park:Environment")] = (Station.Build, ParkReason.Environment, false),
        [("BuildOpenChange", "ChangeMerged")] = (Station.Merged, null, false),
        [("BuildOpenChange", "ChangeClosed")] = (Station.You, null, false),

        [("BuildOpenChange/Question", "Answer")] = (Station.Build, null, false),
        [("BuildOpenChange/Question", "ChangeMerged")] = (Station.Merged, null, false),
        [("BuildOpenChange/Question", "ChangeClosed")] = (Station.You, null, false),

        [("VerifyOpenChange/Environment", "TryAgain")] = (Station.Verify, null, false),
        [("VerifyOpenChange/Environment", "ChangeMerged")] = (Station.Merged, null, false),
        [("VerifyOpenChange/Environment", "ChangeClosed")] = (Station.You, null, false),

        [("ReviewOpenChange", "ReviewPassed")] = (Station.You, null, false),
        [("ReviewOpenChange", "FailRound")] = (Station.Build, null, false),
        [("ReviewOpenChange", "Park:UsageLimit")] = (Station.Review, ParkReason.UsageLimit, false),
        [("ReviewOpenChange", "Park:Environment")] = (Station.Review, ParkReason.Environment, false),
        [("ReviewOpenChange", "ChangeMerged")] = (Station.Merged, null, false),
        [("ReviewOpenChange", "ChangeClosed")] = (Station.You, null, false),

        [("YouOpenChange", "Post")] = (Station.Deliver, null, false),
        [("YouOpenChange", "Feedback")] = (Station.Build, null, false),
        [("YouOpenChange", "ChangeMerged")] = (Station.Merged, null, false),
        [("YouOpenChange", "ChangeClosed")] = (Station.You, null, false),
        [("YouOpenChange", "KeepLocal")] = (Station.You, null, false),
        [("YouOpenChange", "AllowProtectedPaths")] = (Station.You, null, false),

        [("Merged", "Released")] = (Station.Merged, null, false),
        [("MergedOpenChange", "Released")] = (Station.Merged, null, false),

        [("Rejected", "Retry")] = (Station.Queue, null, false),
        [("RejectedOpenChange", "Retry")] = (Station.Queue, null, false),

        [("Queue/Blocker", "BlockersDone")] = (Station.Queue, null, false),
        [("Queue", "RunNext")] = (Station.Queue, null, false),
        [("Queue/Environment", "TryAgain")] = (Station.Queue, null, false),
        [("Spec/Question", "Answer")] = (Station.Spec, null, false),
        [("Spec/UsageLimit", "TryAgain")] = (Station.Spec, null, false),
        [("Spec/Environment", "TryAgain")] = (Station.Spec, null, false),
        [("Build/Question", "Answer")] = (Station.Build, null, false),
        [("Build/Command", "Answer")] = (Station.Build, null, false),
        [("Build/UsageLimit", "TryAgain")] = (Station.Build, null, false),
        [("Build/Environment", "TryAgain")] = (Station.Build, null, false),
        [("Verify/UsageLimit", "TryAgain")] = (Station.Verify, null, false),
        [("Verify/Environment", "TryAgain")] = (Station.Verify, null, false),
        [("Review/UsageLimit", "TryAgain")] = (Station.Review, null, false),
        [("Review/Environment", "TryAgain")] = (Station.Review, null, false),
        [("Deliver/Environment", "TryAgain")] = (Station.Deliver, null, false),
    };

    private readonly JobStateMachine _machine = new();

    public static TheoryData<string, string> LegalPairs()
    {
        TheoryData<string, string> pairs = [];
        foreach ((string state, string move) in LegalMoves.Keys)
        {
            pairs.Add(state, move);
        }

        return pairs;
    }

    public static TheoryData<string, string> RefusedPairs()
    {
        TheoryData<string, string> pairs = [];
        foreach (string state in States.Keys)
        {
            foreach (string move in Moves.Keys)
            {
                if (!LegalMoves.ContainsKey((state, move)))
                {
                    pairs.Add(state, move);
                }
            }
        }

        return pairs;
    }

    [Theory]
    [MemberData(nameof(LegalPairs))]
    public void Apply_LegalMove_ReachesExpectedState(string state, string move)
    {
        (Station station, ParkReason? parkedFor, bool isRejected) = LegalMoves[(state, move)];

        JobRecord moved = _machine.Apply(States[state], Moves[move]);

        Assert.Equal(station, moved.Station);
        Assert.Equal(parkedFor, moved.ParkedFor);
        Assert.Equal(isRejected, moved.IsRejected);
    }

    [Theory]
    [MemberData(nameof(RefusedPairs))]
    public void Apply_IllegalMove_IsRefused(string state, string move)
    {
        Assert.Throws<IllegalJobMoveException>(() => _machine.Apply(States[state], Moves[move]));
    }

    [Fact]
    public void Moves_MatrixCoversEveryMoveTypeAndParkReason()
    {
        HashSet<Type> triedTypes = [.. Moves.Values.Select(move => move.GetType())];
        HashSet<ParkReason> triedReasons = [.. Moves.Values.OfType<JobMove.Park>().Select(park => park.For)];

        Assert.Equal(typeof(JobMove).GetNestedTypes().Length, triedTypes.Count);
        Assert.Equal(Enum.GetValues<ParkReason>().Length, triedReasons.Count);
    }

    [Fact]
    public void Apply_ReleasedAtMerged_MarksTheJobReleasedAndKeepsTheRest()
    {
        JobRecord merged = States["MergedOpenChange"];

        JobRecord moved = _machine.Apply(merged, new JobMove.Released());

        Assert.Equal(merged with { IsReleased = true }, moved);
    }

    [Fact]
    public void Apply_FeedbackAtDeliverWithOpenChange_StartsAFreshBudgetAndKeepsTheChange()
    {
        JobRecord delivered = States["DeliverOpenChange"] with { Round = 3, SpecRounds = 1, IsBaselineGateDone = true };

        JobRecord moved = _machine.Apply(delivered, new JobMove.Feedback());

        Assert.Equal(delivered with { Station = Station.Build, Round = 1, SpecRounds = 0 }, moved);
        Assert.True(JobStateMachine.HasOpenChange(moved));
    }

    [Fact]
    public void Apply_StartOfARunNextJob_ClearsTheMark()
    {
        JobRecord moved = _machine.Apply(NewJob with { RunNextAt = DateTimeOffset.UnixEpoch }, new JobMove.Start(Worktree, Target));

        Assert.Null(moved.RunNextAt);
    }

    [Fact]
    public void Apply_KeepLocalThenBackToReview_KeepsEverythingElse()
    {
        JobRecord atYou = States["YouOpenChange"] with { WorktreeFolder = Worktree, TargetBranch = Target, Reason = "round failed" };

        JobRecord kept = _machine.Apply(atYou, new JobMove.KeepLocal());
        JobRecord back = _machine.Apply(kept, new JobMove.BackToReview());

        Assert.Equal(atYou with { IsKeptLocal = true }, kept);
        Assert.Equal(atYou, back);
    }

    [Fact]
    public void Apply_AllowProtectedPathsAtYou_AddsThePathsOnceAndClearsTheReason()
    {
        JobRecord atYou = States["You"] with { Reason = "protected", AllowedProtectedPaths = ["Directory.Packages.props"] };

        JobRecord moved = _machine.Apply(atYou, new JobMove.AllowProtectedPaths(["directory.packages.props", "keys/a.key"]));

        Assert.Equal(["Directory.Packages.props", "keys/a.key"], moved.AllowedProtectedPaths);
        Assert.Null(moved.Reason);
        Assert.Equal(Station.You, moved.Station);
    }

    [Fact]
    public void Apply_AllowNoProtectedPaths_IsRefused()
    {
        Assert.Throws<IllegalJobMoveException>(() => _machine.Apply(States["You"], new JobMove.AllowProtectedPaths([])));
    }

    [Theory]
    [InlineData("You", "Feedback")]
    [InlineData("Rejected", "Retry")]
    public void Apply_NewBuildBudget_ClearsTheAllowedProtectedPathsAndTheGateFingerprint(string state, string move)
    {
        JobRecord allowed = States[state] with { AllowedProtectedPaths = ["Directory.Packages.props"], GateFingerprint = "a fingerprint" };

        JobRecord moved = _machine.Apply(allowed, Moves[move]);

        Assert.Empty(moved.AllowedProtectedPaths);
        Assert.Null(moved.GateFingerprint);
    }

    [Theory]
    [InlineData("ChangeMerged")]
    [InlineData("ChangeClosed")]
    public void Apply_ChangeEndsWhileKeptLocal_ClearsTheMark(string move)
    {
        JobRecord moved = _machine.Apply(States["YouOpenChangeKeptLocal"], Moves[move]);

        Assert.False(moved.IsKeptLocal);
    }

    [Theory]
    [InlineData("ChangeMerged")]
    [InlineData("ChangeClosed")]
    [InlineData("MergeUnconfirmed")]
    public void Apply_ChangeMovesAfterMergeSent_ClearsTheMark(string move)
    {
        JobRecord moved = _machine.Apply(States["DeliverMergeSent"], Moves[move]);

        Assert.Null(moved.MergeSentAt);
    }

    [Fact]
    public void Station_ListsTheEightBoardStationsInOrder()
    {
        Station[] expected = [Station.Queue, Station.Spec, Station.Build, Station.Verify, Station.Review, Station.You, Station.Deliver, Station.Merged];

        Assert.Equal(expected, Enum.GetValues<Station>());
    }

    [Fact]
    public void Apply_CleanJob_TravelsFromQueueToMerged()
    {
        JobRecord job = NewJob;
        JobMove[] moves =
        [
            new JobMove.Start(Worktree, Target),
            new JobMove.SpecReady(Sonnet, JobRisk.Medium),
            new JobMove.BuildReady(),
            new JobMove.VerifyPassed(),
            new JobMove.ReviewPassed(),
            new JobMove.Post(),
            new JobMove.ChangeOpened("https://host.test/change/1", "Merge it"),
            new JobMove.ChangeMerged(),
        ];
        Station[] expected = [Station.Spec, Station.Build, Station.Verify, Station.Review, Station.You, Station.Deliver, Station.Deliver, Station.Merged];

        for (int index = 0; index < moves.Length; index++)
        {
            job = _machine.Apply(job, moves[index]);
            Assert.Equal(expected[index], job.Station);
        }

        Assert.Equal(1, job.Round);
    }

    [Fact]
    public void Apply_SpecReady_StartsRoundOneWithRoutedModel()
    {
        JobRecord moved = _machine.Apply(States["Spec"], new JobMove.SpecReady(Opus, JobRisk.Medium));

        Assert.Equal(1, moved.Round);
        Assert.Equal(Opus, moved.RoutedBuilderModel);
    }

    [Fact]
    public void Apply_Start_StoresTheWorktreeFolder()
    {
        JobRecord moved = _machine.Apply(NewJob, new JobMove.Start(Worktree, Target));

        Assert.Equal(Worktree, moved.WorktreeFolder);
        Assert.Equal(Target, moved.TargetBranch);
    }

    [Fact]
    public void Apply_FailRoundAtSpecBelowLimit_UsesARoundAndStaysAtSpec()
    {
        JobRecord moved = _machine.Apply(States["Spec"], new JobMove.FailRound("the spec writer crashed"));

        Assert.Equal(Station.Spec, moved.Station);
        Assert.Equal(1, moved.Round);
        Assert.Null(moved.ParkedFor);
        Assert.Equal("the spec writer crashed", moved.Reason);
    }

    [Fact]
    public void Apply_ThreeFailedSpecRuns_ParkTheJobWithTheReason()
    {
        JobRecord job = States["Spec"];

        job = _machine.Apply(job, new JobMove.FailRound("crash 1"));
        job = _machine.Apply(job, new JobMove.FailRound("crash 2"));
        Assert.Null(job.ParkedFor);
        job = _machine.Apply(job, new JobMove.FailRound("timed out"));

        Assert.Equal(Station.Spec, job.Station);
        Assert.Equal(JobStateMachine.DefaultMaxRounds, job.Round);
        Assert.Equal(ParkReason.Question, job.ParkedFor);
        Assert.Equal("timed out", job.Reason);
    }

    [Fact]
    public void Apply_AnswerAfterSpecLimit_LetsTheSpecRunAgainAndParksOnTheNextFailure()
    {
        JobRecord parked = States["Spec"] with { Round = JobStateMachine.DefaultMaxRounds, ParkedFor = ParkReason.Question };

        JobRecord answered = _machine.Apply(parked, new JobMove.Answer());
        Assert.Null(answered.ParkedFor);

        JobRecord failedAgain = _machine.Apply(answered, new JobMove.FailRound("crash"));
        Assert.Equal(ParkReason.Question, failedAgain.ParkedFor);
        Assert.Equal(JobStateMachine.DefaultMaxRounds, failedAgain.Round);
    }

    [Fact]
    public void Apply_SpecReadyAfterFailedSpecRun_TheRoundStaysSpent()
    {
        JobRecord failed = _machine.Apply(States["Spec"], new JobMove.FailRound("crash"));

        JobRecord built = _machine.Apply(failed, new JobMove.SpecReady(Sonnet, JobRisk.Medium));

        Assert.Equal(Station.Build, built.Station);
        Assert.Equal(2, built.Round);
        Assert.Null(built.Reason);
    }

    [Fact]
    public void Apply_SpecReadyAtTheLimit_StaysInsideTheBudget()
    {
        JobRecord spent = States["Spec"] with { Round = JobStateMachine.DefaultMaxRounds };

        JobRecord built = _machine.Apply(spent, new JobMove.SpecReady(Sonnet, JobRisk.Medium));

        Assert.Equal(JobStateMachine.DefaultMaxRounds, built.Round);
        Assert.Equal(Station.You, _machine.Apply(built, new JobMove.FailRound("gate failed")).Station);
    }

    [Fact]
    public void BuilderModel_RoundsUsedBySpecWriter_DoNotCountAsFailedBuilderRounds()
    {
        JobRecord job = States["Spec"];
        job = _machine.Apply(job, new JobMove.FailRound("crash 1"));
        job = _machine.Apply(job, new JobMove.FailRound("crash 2"));

        job = _machine.Apply(job, new JobMove.SpecReady(Sonnet, JobRisk.Medium));

        Assert.Equal(3, job.Round);
        Assert.Equal(Sonnet, JobStateMachine.BuilderModel(job));
    }

    [Fact]
    public void Apply_ChangeMergedWhileParkedForEnvironment_ReachesMergedUnparked()
    {
        JobRecord moved = _machine.Apply(States["DeliverOpenChange/Environment"] with { Reason = "Docker is down" }, new JobMove.ChangeMerged());

        Assert.Equal(Station.Merged, moved.Station);
        Assert.Null(moved.ParkedFor);
        Assert.Null(moved.Reason);
    }

    [Theory]
    [InlineData("Build")]
    [InlineData("Verify")]
    [InlineData("Review")]
    [InlineData("Deliver")]
    [InlineData("DeliverOpenChange")]
    public void Apply_FailRoundBelowLimit_StartsNextRoundAtBuild(string state)
    {
        JobRecord moved = _machine.Apply(States[state], new JobMove.FailRound("gate failed"));

        Assert.Equal(Station.Build, moved.Station);
        Assert.Equal(2, moved.Round);
        Assert.Equal("gate failed", moved.Reason);
    }

    [Theory]
    [InlineData("Build")]
    [InlineData("Verify")]
    [InlineData("Review")]
    [InlineData("Deliver")]
    [InlineData("DeliverOpenChange")]
    public void Apply_FailRoundAtLimit_GoesToYouWithReason(string state)
    {
        JobRecord lastRound = States[state] with { Round = JobStateMachine.DefaultMaxRounds };

        JobRecord moved = _machine.Apply(lastRound, new JobMove.FailRound("review asked for changes"));

        Assert.Equal(Station.You, moved.Station);
        Assert.Equal(JobStateMachine.DefaultMaxRounds, moved.Round);
        Assert.Equal("review asked for changes", moved.Reason);
    }

    [Fact]
    public void Apply_ThreeFailedRounds_ReachYouAfterExactlyThreeBuilds()
    {
        JobRecord job = States["Build"];
        int builds = 1;

        while (job.Station == Station.Build)
        {
            job = _machine.Apply(job, new JobMove.BuildReady());
            job = _machine.Apply(job, new JobMove.FailRound("gate failed"));
            builds += job.Station == Station.Build ? 1 : 0;
        }

        Assert.Equal(Station.You, job.Station);
        Assert.Equal(3, builds);
    }

    [Fact]
    public void Apply_MaxRoundsFromConfig_ReplacesTheDefaultLimit()
    {
        JobStateMachine oneRound = new(maxRounds: 1);

        JobRecord moved = oneRound.Apply(States["Build"], new JobMove.FailRound("gate failed"));

        Assert.Equal(Station.You, moved.Station);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_MaxRoundsBelowOne_Throws(int maxRounds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new JobStateMachine(maxRounds));
    }

    [Fact]
    public void Apply_ReviewPassedWithASummaryProblem_GoesToYouWithTheReasonAndKeepsTheRound()
    {
        JobRecord atReview = BuiltJob with { Station = Station.Review, Round = 2 };

        JobRecord job = _machine.Apply(atReview, new JobMove.ReviewPassed("no delivery text"));

        Assert.Equal((Station.You, 2, "no delivery text"), (job.Station, job.Round, job.Reason));
    }

    [Fact]
    public void Apply_FeedbackAtLimit_GivesAFreshBudget()
    {
        JobRecord spent = BuiltJob with { Station = Station.You, Round = JobStateMachine.DefaultMaxRounds, Reason = "gate failed" };

        JobRecord job = _machine.Apply(spent, new JobMove.Feedback());

        Assert.Equal(Station.Build, job.Station);
        Assert.Equal(1, job.Round);
        Assert.Null(job.Reason);

        job = _machine.Apply(job, new JobMove.FailRound("gate failed"));
        Assert.Equal((Station.Build, 2), (job.Station, job.Round));
        job = _machine.Apply(job, new JobMove.FailRound("gate failed"));
        Assert.Equal((Station.Build, 3), (job.Station, job.Round));
        job = _machine.Apply(job, new JobMove.FailRound("gate failed"));
        Assert.Equal((Station.You, 3), (job.Station, job.Round));
    }

    [Fact]
    public void BuilderModel_SonnetAfterTwoFailedRounds_StepsUpToOpus()
    {
        JobRecord job = States["Build"];
        Assert.Equal(Sonnet, JobStateMachine.BuilderModel(job));

        job = _machine.Apply(job, new JobMove.FailRound("gate failed"));
        Assert.Equal(Sonnet, JobStateMachine.BuilderModel(job));

        job = _machine.Apply(job, new JobMove.FailRound("gate failed"));
        Assert.Equal(3, job.Round);
        Assert.Equal(Opus, JobStateMachine.BuilderModel(job));
    }

    [Fact]
    public void BuilderModel_ClientStepUp_StepsFromItsFirstModelToItsSecond()
    {
        BuilderStepUp stepUp = new("gpt-small", "gpt-large");
        JobRecord job = States["Build"] with { RoutedBuilderModel = "gpt-small" };
        Assert.Equal("gpt-small", JobStateMachine.BuilderModel(job, stepUp));

        job = _machine.Apply(job, new JobMove.FailRound("gate failed"));
        job = _machine.Apply(job, new JobMove.FailRound("gate failed"));

        Assert.Equal("gpt-large", JobStateMachine.BuilderModel(job, stepUp));
        Assert.Equal("gpt-small", JobStateMachine.BuilderModel(job with { RoutedBuilderModel = "gpt-small" }, BuilderStepUp.Default));
        Assert.Equal(Sonnet, JobStateMachine.BuilderModel(job with { RoutedBuilderModel = Sonnet }, stepUp));
    }

    [Fact]
    public void BuilderModel_RoutedToOpus_StaysOpusEveryRound()
    {
        JobRecord job = States["Build"] with { RoutedBuilderModel = Opus };

        Assert.Equal(Opus, JobStateMachine.BuilderModel(job));
        job = _machine.Apply(job, new JobMove.FailRound("gate failed"));
        Assert.Equal(Opus, JobStateMachine.BuilderModel(job));
    }

    [Fact]
    public void BuilderModel_LongerBudget_StaysOnOpusAfterStepUp()
    {
        JobStateMachine fiveRounds = new(maxRounds: 5);
        JobRecord job = States["Build"] with { Round = 3 };

        job = fiveRounds.Apply(job, new JobMove.FailRound("gate failed"));

        Assert.Equal(4, job.Round);
        Assert.Equal(Opus, JobStateMachine.BuilderModel(job));
    }

    [Fact]
    public void BuilderModel_AfterFeedback_ReturnsToRoutedModel()
    {
        JobRecord steppedUp = BuiltJob with { Station = Station.You, Round = 3 };
        Assert.Equal(Opus, JobStateMachine.BuilderModel(steppedUp));

        JobRecord job = _machine.Apply(steppedUp, new JobMove.Feedback());

        Assert.Equal(Sonnet, JobStateMachine.BuilderModel(job));
    }

    [Fact]
    public void BuilderModel_BeforeSpecReady_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => JobStateMachine.BuilderModel(NewJob));
    }

    [Theory]
    [InlineData("Build", ParkReason.Question, "Answer")]
    [InlineData("Build", ParkReason.Command, "Answer")]
    [InlineData("Build", ParkReason.UsageLimit, "TryAgain")]
    [InlineData("Verify", ParkReason.UsageLimit, "TryAgain")]
    [InlineData("Verify", ParkReason.Environment, "TryAgain")]
    [InlineData("Review", ParkReason.UsageLimit, "TryAgain")]
    [InlineData("Deliver", ParkReason.Environment, "TryAgain")]
    public void Apply_ParkAndReturn_KeepsStationAndUsesNoRound(string state, ParkReason reason, string returnMove)
    {
        JobRecord start = States[state] with { Round = 2 };

        JobRecord parked = _machine.Apply(start, new JobMove.Park(reason, "the exact command"));
        Assert.Equal(reason, parked.ParkedFor);
        Assert.Equal("the exact command", parked.Reason);
        Assert.Equal(start.Station, parked.Station);
        Assert.Equal(2, parked.Round);

        JobRecord returned = _machine.Apply(parked, Moves[returnMove]);
        Assert.Equal(start, returned);
    }

    [Theory]
    [InlineData("Build", "TryAgain")]
    [InlineData("BuildOpenChange", "ChangeMerged")]
    [InlineData("BuildOpenChange", "ChangeClosed")]
    public void Apply_LoginFailure_KeepsTheFlagUntilTheJobLeavesThePark(string state, string move)
    {
        JobRecord parked = _machine.Apply(States[state], new JobMove.Park(ParkReason.UsageLimit, "any text", IsLoginFailure: true));
        Assert.True(parked.IsLoginFailure);
        Assert.Equal(ParkReason.UsageLimit, parked.ParkedFor);

        JobRecord moved = _machine.Apply(parked, Moves[move]);

        Assert.False(moved.IsLoginFailure);
        Assert.Null(moved.ParkedFor);
    }

    [Fact]
    public void Apply_BlockersDone_LetsTheJobStartFromQueue()
    {
        JobRecord parked = _machine.Apply(NewJob, new JobMove.Park(ParkReason.Blocker, "waits on ticket-0"));

        JobRecord released = _machine.Apply(parked, new JobMove.BlockersDone());

        Assert.Equal(NewJob, released);
        Assert.Equal(Station.Spec, _machine.Apply(released, new JobMove.Start(Worktree, Target)).Station);
    }

    [Fact]
    public void Apply_Reject_EndsTheJobAtYou()
    {
        JobRecord rejected = _machine.Apply(States["You"] with { Reason = "gate failed" }, new JobMove.Reject());

        Assert.True(rejected.IsRejected);
        Assert.Null(rejected.Reason);
    }

    [Fact]
    public void Apply_Retry_RestartsTheRejectedJobFromQueue()
    {
        JobRecord rejected = States["Rejected"] with { WorktreeFolder = Worktree, TargetBranch = Target, DeniedCommands = ["ssh -V"], Round = 3, SpecRounds = 1, ChangeUrl = "https://host.test/change/1", ChangeNextStep = "Merge it", IsBaselineGateDone = true, SpecApproval = SpecApproval.Approved };

        JobRecord retried = _machine.Apply(rejected, new JobMove.Retry());

        Assert.Equal(NewJob, retried);
    }

    [Fact]
    public void Apply_SpecReadyAfterApproval_ClearsTheApproval()
    {
        JobRecord moved = _machine.Apply(States["Spec"] with { SpecApproval = SpecApproval.Approved }, new JobMove.SpecReady(Sonnet, JobRisk.High));

        Assert.Equal(Station.Build, moved.Station);
        Assert.Null(moved.SpecApproval);
    }

    [Fact]
    public void Apply_ChangeOpened_StoresAddressAndNextStep()
    {
        JobRecord moved = _machine.Apply(States["Deliver"], new JobMove.ChangeOpened("https://host.test/change/2", "Merge change 2"));

        Assert.Equal("https://host.test/change/2", moved.ChangeUrl);
        Assert.Equal("Merge change 2", moved.ChangeNextStep);
    }

    [Fact]
    public void Apply_ChangeClosed_ReturnsToYouAndForgetsTheChange()
    {
        JobRecord moved = _machine.Apply(States["DeliverOpenChange"], new JobMove.ChangeClosed("closed without a merge"));

        Assert.Equal(Station.You, moved.Station);
        Assert.Equal("closed without a merge", moved.Reason);
        Assert.Null(moved.ChangeUrl);
        Assert.Null(moved.ChangeNextStep);
    }

    [Fact]
    public void Apply_FailRoundWithOpenChange_KeepsTheChangeForTheNextDelivery()
    {
        JobRecord moved = _machine.Apply(States["DeliverOpenChange"], new JobMove.FailRound("gate failed after the target branch moved"));

        Assert.Equal(Station.Build, moved.Station);
        Assert.Equal("https://host.test/change/1", moved.ChangeUrl);
    }

    [Fact]
    public void Apply_PostAndResync_MarkTheDeliveryAsPendingUntilTheChangeOpens()
    {
        JobRecord approved = _machine.Apply(States["You"], new JobMove.Post());
        Assert.True(approved.IsDeliveryPending);

        JobRecord opened = _machine.Apply(approved, new JobMove.ChangeOpened(ChangeUrl, "Merge it"));
        Assert.False(opened.IsDeliveryPending);

        JobRecord resync = _machine.Apply(opened, new JobMove.Resync());
        Assert.True(resync.IsDeliveryPending);
        Assert.Equal(ChangeUrl, resync.ChangeUrl);
    }

    [Fact]
    public void Apply_BranchTaken_ReturnsTheJobToYouWithTheReasonAndKeepsTheChange()
    {
        JobRecord moved = _machine.Apply(States["DeliverOpenChange"], new JobMove.BranchTaken("Commits came in."));

        Assert.Equal(Station.You, moved.Station);
        Assert.Equal("Commits came in.", moved.Reason);
        Assert.Equal(ChangeUrl, moved.ChangeUrl);
        Assert.Null(moved.ChangeNextStep);
        Assert.False(moved.IsDeliveryPending);
    }

    [Theory]
    [InlineData(1, Station.Build)]
    [InlineData(JobStateMachine.DefaultMaxRounds, Station.You)]
    public void Apply_FailRoundDuringDelivery_EndsThePendingDeliveryAndKeepsTheChange(int round, Station expected)
    {
        JobRecord moved = _machine.Apply(States["DeliverPendingOpenChange"] with { Round = round }, new JobMove.FailRound("gate failed"));

        Assert.Equal(expected, moved.Station);
        Assert.False(moved.IsDeliveryPending);
        Assert.Equal(ChangeUrl, moved.ChangeUrl);
    }

    [Theory]
    [InlineData("BuildOpenChange/Question")]
    [InlineData("VerifyOpenChange/Environment")]
    [InlineData("YouOpenChange")]
    [InlineData("DeliverPendingOpenChange")]
    public void Apply_ChangeClosedWithOpenChange_ReturnsToYouUnparkedAndForgetsTheChange(string state)
    {
        JobRecord moved = _machine.Apply(States[state], new JobMove.ChangeClosed("closed without a merge"));

        Assert.Equal(Station.You, moved.Station);
        Assert.Null(moved.ParkedFor);
        Assert.False(moved.IsDeliveryPending);
        Assert.Null(moved.ChangeUrl);
        Assert.Equal("closed without a merge", moved.Reason);
    }

    [Fact]
    public void Apply_RejectWithOpenChange_IsRefused()
    {
        Assert.Throws<IllegalJobMoveException>(() => _machine.Apply(States["YouOpenChange"], new JobMove.Reject()));
    }

    [Fact]
    public void Apply_NextMove_ClearsTheReason()
    {
        JobRecord failed = _machine.Apply(States["Verify"], new JobMove.FailRound("gate failed"));

        JobRecord built = _machine.Apply(failed, new JobMove.BuildReady());

        Assert.Null(built.Reason);
    }

    [Fact]
    public void Apply_IllegalMove_NamesJobStationAndMove()
    {
        IllegalJobMoveException refused = Assert.Throws<IllegalJobMoveException>(() => _machine.Apply(States["Queue"], new JobMove.Post()));

        Assert.Contains("job-1", refused.Message);
        Assert.Contains(nameof(Station.Queue), refused.Message);
        Assert.Contains(nameof(JobMove.Post), refused.Message);
    }
}
