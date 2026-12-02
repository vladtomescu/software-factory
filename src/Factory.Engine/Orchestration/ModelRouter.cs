using Factory.Engine.Clients;
using Factory.Engine.Jobs;

namespace Factory.Engine.Orchestration;

/// <summary>One reviewer run: its role, its model and the file it writes into the round folder.</summary>
public sealed record ReviewerAssignment(string Role, string Model, string FileName);

/// <summary>Chooses the model of each role from the client config and the job's risk. The <c>opus</c> step-up after failed rounds stays in <see cref="JobStateMachine.BuilderModel"/>.</summary>
public sealed class ModelRouter(ClientConfig config)
{
    public const string SpecWriterRole = "spec-writer";
    public const string BuilderRole = "builder";
    public const string VerifierRole = "verifier";
    public const string CodeReviewerRole = "reviewer-code";
    public const string SecurityReviewerRole = "reviewer-security";
    public const string CodeReviewFileName = "review-code.md";
    public const string SecurityReviewFileName = "review-security.md";

    /// <summary>The risk used before the spec writer has rated the job.</summary>
    private const JobRisk UnratedRisk = JobRisk.Medium;

    /// <summary>The builder model the rated risk routes to. Pass it to <see cref="JobMove.SpecReady"/>, which stores it for <see cref="JobStateMachine.BuilderModel"/>.</summary>
    public string RoutedBuilderModel(JobRisk risk)
    {
        return ModelFor(BuilderRole, risk);
    }

    /// <summary>The model of any role for the job's risk. A job without a rating uses medium.</summary>
    public string ModelFor(string role, JobRisk? risk)
    {
        if (!config.Models.TryGetValue(role, out RoleModel? model))
        {
            throw new InvalidOperationException($"Client config has no model for role '{role}'.");
        }

        return model.For(risk ?? UnratedRisk);
    }

    /// <summary>The reviewers of a round. The code reviewer always runs, and the security reviewer runs when the job needs a security review. The security reviewer is the last one.</summary>
    public IReadOnlyList<ReviewerAssignment> Reviewers(JobRisk? risk, bool securitySurface)
    {
        List<ReviewerAssignment> reviewers = [new(CodeReviewerRole, ModelFor(CodeReviewerRole, risk), CodeReviewFileName)];
        if (securitySurface)
        {
            reviewers.Add(new(SecurityReviewerRole, ModelFor(SecurityReviewerRole, risk), SecurityReviewFileName));
        }

        return reviewers;
    }
}
