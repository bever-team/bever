using Bever.Core;
using Bever.Model;
using Xunit;

namespace Bever.Core.Tests;

public sealed class WhenCompilerTests
{
    private const string Claim = """
        Identity
        Role Finance

        Entity Claim
            Field Title Text(200)
            Field Employee -> Identity
            Field Amount Money?
            Field Status State(Draft, Submitted, Approved, Rejected) = Draft

        Action Create Claim
            By Employee

        """;

    [Fact]
    public void PutsTheConditionOnEachRuleOfItsBlock()
    {
        var result = Compile(Claim + """
            Action Update, Delete Claim
                When Status In (Draft, Rejected)
                    By Employee
                    By Finance
                By Finance

            Action Read Claim
                By Employee
                When Status != Draft
                    By Finance
            """);

        Assert.True(result.Success, Diagnostics(result));
        var update = result.Model.Actions.Single(action => action.Verb == "Update");
        Assert.Equal([("Path", true), ("Role", true), ("Role", false)], update.Authorizations.Select(rule => (rule.Kind, rule.Condition is not null)));
        var condition = update.Authorizations[0].Condition!;
        Assert.Equal("In", condition.Kind);
        Assert.Equal(["Draft", "Rejected"], condition.Operands.Skip(1).Select(operand => operand.Literal!.Value));
        Assert.Same(condition, update.Authorizations[1].Condition);
        Assert.Equal(update.Authorizations.Count, result.Model.Actions.Single(action => action.Verb == "Delete").Authorizations.Count);

        var read = result.Model.Actions.Single(action => action.Verb == "Read");
        Assert.Null(read.Authorizations[0].Condition);
        Assert.Equal(("Compare", "!="), (read.Authorizations[1].Condition!.Kind, read.Authorizations[1].Condition!.Operator));
    }

    [Fact]
    public void TransitionsAndWhenOnlyActionsTakeConditions()
    {
        var result = Compile(Claim + """
            Action Approve Claim
                Transition Status Submitted -> Approved
                When Amount != Null And Amount <= 1000
                    By Finance
            """);

        Assert.True(result.Success, Diagnostics(result));
        var approve = Assert.Single(result.Model.Actions, action => action.Verb == "Transition");
        Assert.Equal("And", Assert.Single(approve.Authorizations).Condition!.Kind);
    }

    [Theory]
    [InlineData("Action Crud Claim\n    When Status = Draft\n        By Employee", "BEV2010", "not valid on Create")]
    [InlineData("Action Update Claim\n    When Status = Draft\n    By Employee", "BEV2010", "needs the 'By' lines it applies to")]
    [InlineData("Action Update Claim\n    When Colour = Red\n        By Employee", "BEV6002", "'Colour' is not a field of 'Claim'")]
    [InlineData("Action Update Claim\n    When Status = Paid\n        By Employee", "BEV6002", "'Paid' is not a valid value for 'Status'")]
    [InlineData("Action Update Claim\n    When\n        By Employee", "BEV6002", "A condition is required")]
    [InlineData("Action Update Claim\n    When Status = Draft\n        OrderBy Title\n    By Employee", "BEV0009", "Only 'By' lines go under 'When'")]
    [InlineData("Action Update Claim\n    By Employee Where Status = Draft", "BEV3005", "'When <condition>'")]
    public void RejectsInvalidWhenBlocks(string action, string code, string message)
    {
        var result = Compile(Claim + action);

        Assert.False(result.Success);
        var diagnostic = Assert.Single(result.Diagnostics, item => item.Code == code);
        Assert.Contains(message, diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MembersIndentedLessThanTheFirstAreRejectedNotReparsed()
    {
        var result = Compile(Claim + "Action Read Claim\n        By Finance\n    When Status = Submitted\n            By Finance\n        By Anyone");

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, item => item.Code == "BEV0009" && item.Message.Contains("must line up with the first one", StringComparison.Ordinal));
    }

    [Fact]
    public void EnumOptionsMayStillUseConditionWords()
    {
        var result = Compile("Entity Flag\n    Field Name Text(10)\n    Field Answer Enum(True, False) = True\n    Rule Answer = True \"Must be true\"");

        Assert.True(result.Success, Diagnostics(result));
    }

    [Fact]
    public void ByLinesAfterAWhenBlockBelongToTheAction()
    {
        var result = Compile(Claim + "Action Update Claim\n    When Status = Draft\n        By Employee\n    By Finance");

        Assert.True(result.Success, Diagnostics(result));
        Assert.Equal([true, false], result.Model.Actions.Single(action => action.Verb == "Update").Authorizations.Select(rule => rule.Condition is not null));
    }

    private static CompilationResult Compile(string source) =>
        new BeverCompiler().Compile([new SourceText("claims.bev", source)]);

    private static string Diagnostics(CompilationResult result) =>
        string.Join(Environment.NewLine, result.Diagnostics.Select(item => item.ToString()));
}
