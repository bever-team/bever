using Bever.Core;
using Bever.Model;
using Xunit;

namespace Bever.Core.Tests;

public sealed class PathCompilerTests
{
    private const string Claims = """
        Identity
        Role Finance

        Entity Department
            Field Name Text(100)
            Field Head -> Identity

        Entity Category
            Field Name Text(60)
            Field LimitPerItem Money?

        Entity Claim
            Field Title Text(200)
            Field Employee -> Identity
            Field Department -> Department
            Field Status State(Draft, Submitted) = Draft

        Entity Expense
            Field Claim -> Claim
            Field Category -> Category
            Field Merchant Text(120)
            Field Amount Money

        Action Read Department
            By Authenticated

        Action Read Category
            By Authenticated

        Action Read Claim
            By Employee

        """;

    [Fact]
    public void PathsWorkEverywhereAFieldIsNamed()
    {
        var result = Compile(Claims.Replace("""
                Field Amount Money

            """, """
                Field Amount Money

                Rule Amount <= Category/LimitPerItem "Amount is over the category limit"
                Rule Claim/Status = Draft "Add expenses to a draft claim"

                Present
                    Field Claim/Status
                        Label "Claim status"
                    Listing
                        Fields Merchant, Amount, Claim/Title, Claim/Department/Name
                    Details
                        Fields Merchant, Category/Name

            """, StringComparison.Ordinal) + """
            Action Create, Read Expense
                By Claim/Employee
                By Claim/Department/Head
                OrderBy Claim/Title
                SearchBy Merchant, Claim/Title

            Action Update, Delete Expense
                When Claim/Status = Draft
                    By Claim/Employee
            """);

        Assert.True(result.Success, Diagnostics(result));
        var expense = result.Model.Entities.Single(entity => entity.Name == "Expense");
        Assert.Equal(["Category", "LimitPerItem"], expense.Rules[0].Condition!.Operands[1].Path!.Segments);
        Assert.Equal(["Claim", "Status"], expense.Rules[1].Condition!.Operands[0].Path!.Segments);
        Assert.Equal(["Claim/Title", "Claim/Department/Name"], expense.Presentation!.Listing!.Fields!.Skip(2).Select(path => string.Join('/', path.Segments)));
        Assert.Equal("Claim status", Assert.Single(expense.Presentation.Fields).Label);

        var read = result.Model.Actions.Single(action => action is { Verb: "Read", Entity: "Expense" });
        Assert.Equal(["Claim/Employee", "Claim/Department/Head"], read.Authorizations.Select(rule => string.Join('/', rule.Path!.Segments)));
        Assert.Equal(["Claim", "Title"], read.OrderBy!.Path!.Segments);
        Assert.Equal(["Claim", "Title"], read.SearchBy![1].Segments);
        var update = result.Model.Actions.Single(action => action is { Verb: "Update", Entity: "Expense" });
        Assert.Equal(["Claim", "Status"], update.Authorizations[0].Condition!.Operands[0].Path!.Segments);
    }

    [Theory]
    [InlineData("Action Read Expense\n    By Claim/Title", "BEV3020", "needs 'Title' on 'Claim' to reference Identity")]
    [InlineData("Action Read Expense\n    By Merchant/Owner", "BEV3038", "'Merchant' is not a relationship to an entity")]
    [InlineData("Action Read Expense\n    By Claim/Employee/Email", "BEV3038", "'Claim/Employee' is not a relationship to an entity")]
    [InlineData("Action Read Expense\n    By Claim/Missing/Head", "BEV3038", "'Missing' in 'Claim/Missing/Head' is not a field of 'Claim'")]
    [InlineData("Action Read Expense\n    By Authenticated\n    OrderBy Claim/Department", "BEV3007", "cannot sort by relationship field 'Claim/Department'")]
    [InlineData("Action Read Expense\n    By Authenticated\n    SearchBy Claim/Colour", "BEV3017", "unknown field 'Colour' on entity 'Claim'")]
    [InlineData("Action Update Expense\n    When Claim/Colour = Red\n        By Authenticated", "BEV6002", "'Colour' in 'Claim/Colour' is not a field of 'Claim'")]
    [InlineData("Action Submit Expense\n    Transition Claim/Status Draft -> Submitted\n    By Authenticated", "BEV3038", "takes a field of the entity itself")]
    public void RejectsInvalidPaths(string action, string code, string message)
    {
        var result = Compile(Claims + action);

        Assert.False(result.Success);
        var diagnostic = Assert.Single(result.Diagnostics, item => item.Code == code);
        Assert.Contains(message, diagnostic.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Listing\n            Fields Claim/Department", "ends at a relationship")]
    [InlineData("Creating\n            Fields Merchant, Claim/Title", "takes a field of the entity itself")]
    [InlineData("RecordLabel Claim/Title", "takes a field of the entity itself")]
    [InlineData("Listing\n            Fields Claim/Colour", "'Claim' has no field 'Colour'")]
    public void PresentationShowsPathsOnlyInListingAndDetails(string present, string message)
    {
        var result = Compile(Claims.Replace("    Field Amount Money\n", $"    Field Amount Money\n    Present\n        {present}\n", StringComparison.Ordinal) + "Action Crud Expense\n    By Authenticated");

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Message.Contains(message, StringComparison.Ordinal));
    }

    private static CompilationResult Compile(string source) =>
        new BeverCompiler().Compile([new SourceText("claims.bev", source)]);

    private static string Diagnostics(CompilationResult result) =>
        string.Join(Environment.NewLine, result.Diagnostics.Select(item => item.ToString()));
}
