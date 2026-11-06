using Factory.Engine.Clients;
using Factory.Engine.Jobs;
using Factory.Engine.Orchestration;
using Xunit;

namespace Factory.Engine.Tests;

public class ModelRouterTests
{
    private const string Sonnet = "sonnet";
    private const string Opus = "opus";

    private static readonly ClientConfig Config = new()
    {
        Models = new Dictionary<string, RoleModel>
        {
            [ModelRouter.SpecWriterRole] = new(Opus, Opus, Opus),
            [ModelRouter.BuilderRole] = new(Sonnet, Sonnet, Opus),
            [ModelRouter.VerifierRole] = new(Sonnet, Sonnet, Sonnet),
            [ModelRouter.CodeReviewerRole] = new(Sonnet, Opus, Opus),
            [ModelRouter.SecurityReviewerRole] = new(Opus, Opus, Opus),
        },
    };

    private static readonly JobRecord SpecJob = new()
    {
        Id = "job-1",
        TicketId = "ticket-1",
        TicketUrl = "https://tracker.test/ticket-1",
        Station = Station.Spec,
    };

    private readonly ModelRouter _router = new(Config);

    [Theory]
    [InlineData(JobRisk.Low, Sonnet)]
    [InlineData(JobRisk.Medium, Sonnet)]
    [InlineData(JobRisk.High, Opus)]
    public void RoutedBuilderModel_EachRisk_GivesTheConfiguredModel(JobRisk risk, string expected)
    {
        Assert.Equal(expected, _router.RoutedBuilderModel(risk));
    }

    [Theory]
    [InlineData(JobRisk.Low, Sonnet)]
    [InlineData(JobRisk.Medium, Opus)]
    [InlineData(JobRisk.High, Opus)]
    public void Reviewers_EachRisk_RoutesTheCodeReviewer(JobRisk risk, string expected)
    {
        ReviewerAssignment reviewer = Assert.Single(_router.Reviewers(risk, securitySurface: false));

        Assert.Equal(ModelRouter.CodeReviewerRole, reviewer.Role);
        Assert.Equal("review-code.md", reviewer.FileName);
        Assert.Equal(expected, reviewer.Model);
    }

    [Theory]
    [InlineData(JobRisk.Low)]
    [InlineData(JobRisk.Medium)]
    [InlineData(JobRisk.High)]
    public void Reviewers_SecuritySurface_AddsASecurityReviewerOnOpus(JobRisk risk)
    {
        IReadOnlyList<ReviewerAssignment> reviewers = _router.Reviewers(risk, securitySurface: true);

        Assert.Equal([ModelRouter.CodeReviewerRole, ModelRouter.SecurityReviewerRole], reviewers.Select(reviewer => reviewer.Role));
        Assert.Equal("review-security.md", reviewers[1].FileName);
        Assert.Equal(Opus, reviewers[1].Model);
    }

    [Fact]
    public void ModelFor_Verifier_UsesSonnetForEveryRisk()
    {
        Assert.All(Enum.GetValues<JobRisk>(), risk => Assert.Equal(Sonnet, _router.ModelFor(ModelRouter.VerifierRole, risk)));
    }

    [Fact]
    public void ModelFor_BeforeTheSpecIsRated_UsesMedium()
    {
        Assert.Equal(Opus, _router.ModelFor(ModelRouter.CodeReviewerRole, null));
    }

    [Fact]
    public void ModelFor_UnknownRole_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => _router.ModelFor("nobody", JobRisk.Low));
    }

    [Fact]
    public void RoutedBuilderModel_ThroughTheStateMachine_StepsUpToOpusAfterTwoFailedRounds()
    {
        JobStateMachine machine = new();

        JobRecord job = machine.Apply(SpecJob, new JobMove.SpecReady(_router.RoutedBuilderModel(JobRisk.Low), JobRisk.Low));
        Assert.Equal(Sonnet, JobStateMachine.BuilderModel(job));
        job = machine.Apply(job, new JobMove.FailRound("gate failed"));
        Assert.Equal(Sonnet, JobStateMachine.BuilderModel(job));
        job = machine.Apply(job, new JobMove.FailRound("gate failed"));

        Assert.Equal(Opus, JobStateMachine.BuilderModel(job));
        Assert.Equal(JobRisk.Low, job.Risk);
    }

    [Fact]
    public void Risk_AfterRestartOfTheEngine_StillRoutesTheReviewer()
    {
        string root = Path.Combine(Path.GetTempPath(), "router-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            JobRecord job = new JobStateMachine().Apply(SpecJob, new JobMove.SpecReady(Sonnet, JobRisk.High));
            new JobStore(root).Save(job);

            JobRecord reloaded = new JobStore(root).Load("job-1")!;

            Assert.Equal(JobRisk.High, reloaded.Risk);
            Assert.Equal(Opus, _router.Reviewers(reloaded.Risk, securitySurface: false)[0].Model);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Apply_Retry_ClearsTheRisk()
    {
        JobStateMachine machine = new();
        JobRecord job = machine.Apply(SpecJob, new JobMove.SpecReady(Sonnet, JobRisk.Low)) with { Station = Station.You };

        job = machine.Apply(machine.Apply(job, new JobMove.Reject()), new JobMove.Retry());

        Assert.Null(job.Risk);
    }
}
