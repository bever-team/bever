using Bever.Core;
using Bever.Model;
using Xunit;

namespace Bever.Core.Tests;

public sealed class TransitionCompilerTests
{
    private const string Claim = """
        Identity
        Role Finance

        Entity Claim
            Field Title Text(200)
            Field Employee -> Identity
            Field Status State(Draft, Submitted, Approved, Rejected) = Draft

        Action Create, Read Claim
            By Employee
        """;

    [Fact]
    public void CompilesStateFieldsAndNamedTransitions()
    {
        var result = Compile(Claim + """

            Action Submit Claim
                Transition Status Draft, Rejected -> Submitted
                By Employee

            Action Approve Claim
                Transition Status Submitted -> Approved
                By Finance
            """);

        Assert.True(result.Success, Diagnostics(result));
        var status = result.Model.Entities[0].Fields.Single(field => field.Name == "Status");
        Assert.Equal("State", status.Type!.Kind);
        Assert.False(status.Type.Nullable);
        Assert.Equal(["Draft", "Submitted", "Approved", "Rejected"], status.Type.Options.Select(option => option.Name));
        Assert.Equal("Draft", status.DefaultValue!.Value);

        var submit = result.Model.Actions.Single(action => action.Name == "Submit");
        Assert.Equal(("Transition", "Claim"), (submit.Verb, submit.Entity));
        Assert.Equal(["Status"], submit.Transition!.Field!.Segments);
        Assert.Equal(["Draft", "Rejected"], submit.Transition.From);
        Assert.Equal("Submitted", submit.Transition.To);
        Assert.Equal("Path", Assert.Single(submit.Authorizations).Kind);
        Assert.Equal("Role", Assert.Single(result.Model.Actions.Single(action => action.Name == "Approve").Authorizations).Kind);
    }

    [Fact]
    public void StatesWorkInRulesOrderingAndLabelsLikeEnums()
    {
        var result = Compile("""
            Entity Claim
                Field Status State(Draft, Submitted) = Draft
                Field Note Text(200)?

                Rule Status = Draft Or Note != Null "Explain the submission"

                Present
                    RecordLabel Status

            Action Read Claim
                By Anyone
                OrderBy Status Desc
            """);

        Assert.True(result.Success, Diagnostics(result));
        Assert.Equal("Identifier", result.Model.Entities[0].Rules[0].Condition!.Operands[0].Operands[1].Literal!.Kind);
    }

    [Theory]
    [InlineData("Field Status State(Draft, Done)", "needs its initial state as the default")]
    [InlineData("Field Status State(Draft, Done)? = Draft", "always has a value")]
    [InlineData("Field Status State(Draft = 1, Done) = Draft", "always has a value")]
    [InlineData("Field Status State(Draft, Done) = Closed", "must be one of Draft, Done")]
    [InlineData("Field Status State(Draft, Null) = Draft", "'Null' is a keyword in conditions")]
    public void RejectsInvalidStateFields(string field, string message)
    {
        var result = Compile($"Entity Claim\n    Field Title Text(10)\n    {field}");

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Message.Contains(message, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Action Submit Claim\n    Transition Title Draft -> Submitted\n    By Employee", "BEV2009", "'Title' is not a State field")]
    [InlineData("Action Submit Claim\n    Transition Status Draft -> Paid\n    By Employee", "BEV2009", "'Paid' is not a state of 'Status'")]
    [InlineData("Action Submit Claim\n    Transition Status Draft, Draft -> Submitted\n    By Employee", "BEV2009", "each state it leaves once")]
    [InlineData("Action Submit Claim\n    Transition Status Draft -> Draft\n    By Employee", "BEV2009", "cannot leave 'Draft' for 'Draft'")]
    [InlineData("Action Submit Claim\n    Transition Status -> Submitted\n    By Employee", "BEV2009", "Transition takes a state field")]
    [InlineData("Action Submit Claim\n    Transition Status Draft -> Submitted", "BEV2007", "must say who may perform it")]
    [InlineData("Action Update Claim\n    Transition Status Draft -> Submitted\n    By Employee", "BEV2008", "'Update' is not a valid transition name")]
    [InlineData("Action Submit Claim\n    Transition Status Draft -> Submitted\n    Transition Status Submitted -> Approved\n    By Employee", "BEV2008", "one Transition")]
    [InlineData("Action Submit Claim\n    Transition Status Draft -> Submitted\n    By Employee\n    OrderBy Title", "BEV2008", "not under a transition")]
    [InlineData("Action Submit Claim\n    Transition Status Draft -> Submitted\n    By Employee\nAction submit Claim\n    Transition Status Rejected -> Submitted\n    By Employee", "BEV2004", "Duplicate action")]
    [InlineData("Action Submit Claim\n    By Employee", "BEV2003", "give a named action a 'Transition'")]
    [InlineData("Action SendBack Claim\n    Transition Status Submitted -> Draft\n    By Employee\nAction Sendback Claim\n    Transition Status Rejected -> Draft\n    By Employee", "BEV2004", "Duplicate action 'Sendback Claim'")]
    [InlineData("Action update Claim\n    Transition Status Draft -> Submitted\n    By Employee", "BEV2008", "'update' is not a valid transition name")]
    [InlineData("Action Transition Claim\n    Transition Status Draft -> Submitted\n    By Employee", "BEV2008", "'Transition' is not a valid transition name")]
    public void RejectsInvalidTransitions(string action, string code, string message)
    {
        var result = Compile(Claim + "\n" + action);

        Assert.False(result.Success);
        var diagnostic = Assert.Single(result.Diagnostics, item => item.Code == code);
        Assert.Contains(message, diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void StateFieldsCannotBeFormInputs()
    {
        var result = Compile("""
            Entity Claim
                Field Title Text(200)
                Field Status State(Draft, Submitted) = Draft

                Present
                    Creating
                        Fields Title, Status

            Action Create Claim
                By Anyone
            """);

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Message.Contains("changes only through its transitions", StringComparison.Ordinal));
    }

    [Fact]
    public void PresentationOverridesTransitionsByName()
    {
        var result = Compile(Claim.Replace("Action Create, Read Claim", """
                Present
                    Actions
                        Submit
                            Label "Send for approval"
                            Emphasis Primary
                            Place DetailsToolbar

            Action Create, Read Claim
            """, StringComparison.Ordinal) + """

            Action Submit Claim
                Transition Status Draft -> Submitted
                By Employee
            """);

        Assert.True(result.Success, Diagnostics(result));
        var submit = Assert.Single(result.Model.Entities[0].Presentation!.ActionOverrides);
        Assert.Equal(("Submit", "Send for approval", "DetailsToolbar"), (submit.Action!.Name, submit.Label, Assert.Single(submit.Placements!)));
    }

    [Fact]
    public void StateAndTransitionDeclarationsPointToTheirForms()
    {
        var result = Compile("Entity Claim\n    Field Title Text(10)\n    State Status\n        Draft\n\nTransition Claim/Status\n    Draft -> Submitted");

        Assert.Collection(
            result.Diagnostics,
            item => Assert.Contains("A state is a field", item.Message, StringComparison.Ordinal),
            item => Assert.Contains("A transition belongs to an action", item.Message, StringComparison.Ordinal));
    }

    private static CompilationResult Compile(string source) =>
        new BeverCompiler().Compile([new SourceText("claims.bev", source)]);

    private static string Diagnostics(CompilationResult result) =>
        string.Join(Environment.NewLine, result.Diagnostics.Select(item => item.ToString()));
}
