using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bever.Model;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Bever.AspNetCore.Tests;

// Paths through relationships ('Claim/Department/Head') in rules, permissions, lists, and responses, end to end over HTTP.
public sealed class BeverPathTests
{
    private static readonly IdentityModel Identity = new(true, ["Login", "Logout", "Session", "Register"], new IdentitySummaryModel("Email"), [new IdentitySystemTargetModel("Identity", "SystemIdentity", new IdentityLookupModel("IdLabel", true, false))]);

    // Expense lines belong to a claim; the claim's employee and the head of its department see them; the employee
    // edits them while the claim is a draft; an amount may not exceed its category's limit. Only a department's
    // head may read the department itself.
    private static readonly BeverModel Model = new()
    {
        BeverLanguageVersion = BeverModel.LanguageVersion,
        SemanticModelVersion = BeverModel.ModelVersion,
        Identity = Identity,
        Entities =
        [
            Entity("Department", [Text("Name"), Account("Head")]),
            Entity("Category", [Text("Name"), new FieldModel { Name = "LimitPerItem", Type = new FieldTypeModel { Kind = "Primitive", Name = "Money", Nullable = true } }]),
            Entity("Claim", [Text("Title"), Account("Employee"), Reference("Department"), new FieldModel { Name = "Status", Type = new FieldTypeModel("State", null, false, [], new[] { "Draft", "Submitted" }.Select(name => new EnumOptionModel(name, null)).ToList(), []), DefaultValue = new LiteralValueModel("Identifier", "Draft") }]),
            new EntityModel
            {
                Name = "Expense",
                Fields = [Reference("Claim"), Reference("Category"), Text("Merchant"), new FieldModel { Name = "Amount", Type = new FieldTypeModel { Kind = "Primitive", Name = "Money" } }],
                Rules = [new RuleModel(new ExpressionModel("Compare", "<=", [Field("Amount"), Field("Category", "LimitPerItem")]), "Amount is over the category limit", Span())],
                Presentation = new EntityPresentationModel(null, null, null, [], new PresentationSurfaceModel([Path("Merchant"), Path("Claim", "Title"), Path("Claim", "Department", "Name")], Span()), null, null, null, [], Span())
            }
        ],
        Actions =
        [
            Action("Create", "Department", new AuthorizationModel("Authenticated", null)),
            Action("Read", "Department", new AuthorizationModel("Path", Path("Head"))),
            Action("Pick", "Department", new AuthorizationModel("Authenticated", null)),
            Action("Create", "Category", new AuthorizationModel("Authenticated", null)),
            Action("Read", "Category", new AuthorizationModel("Authenticated", null, null, new ExpressionModel("Compare", "!=", [Field("Name"), new ExpressionModel("Literal", literal: new LiteralValueModel("Text", "Secret"))]))),
            Action("Create", "Claim", new AuthorizationModel("Path", Path("Employee"))),
            Action("Read", "Claim", new AuthorizationModel("Path", Path("Employee")), new AuthorizationModel("Path", Path("Department", "Head"))),
            new ActionModel { Verb = "Transition", Entity = "Claim", Name = "Submit", Authorizations = [new AuthorizationModel("Path", Path("Employee"))], Transition = new TransitionModel(Path("Status"), ["Draft"], "Submitted") },
            Action("Create", "Expense", new AuthorizationModel("Path", Path("Claim", "Employee"))),
            new ActionModel
            {
                Verb = "Read", Entity = "Expense", OrderBy = new OrderByModel(Path("Claim", "Title"), "Asc"), SearchBy = [Path("Merchant"), Path("Claim", "Title")],
                Authorizations = [new AuthorizationModel("Path", Path("Claim", "Employee")), new AuthorizationModel("Path", Path("Claim", "Department", "Head"))]
            },
            Action("Update", "Expense", new AuthorizationModel("Path", Path("Claim", "Employee"), null, new ExpressionModel("Compare", "=", [Field("Claim", "Status"), new ExpressionModel("Literal", literal: new LiteralValueModel("Identifier", "Draft"))])))
        ]
    };

    [Fact]
    public async Task PathsDecidePermissionsRulesListsAndResponses()
    {
        var app = await StartAsync();
        await using var _app = app;
        var (ada, adaId) = await RegisterAsync(app, "ada@example.com");
        var (bob, bobId) = await RegisterAsync(app, "bob@example.com");
        var (cem, _) = await RegisterAsync(app, "cem@example.com");

        var sales = await CreateAsync(bob, "departments", new { name = "Sales", head = bobId });
        var meals = await CreateAsync(ada, "categories", new { name = "Meals", limitPerItem = 75 });
        var travel = await CreateAsync(ada, "categories", new { name = "Travel" });
        var trip = await CreateAsync(ada, "claims", new { title = "Berlin trip", employee = adaId, department = sales });
        var visit = await CreateAsync(ada, "claims", new { title = "Antwerp visit", employee = adaId, department = sales });

        // Create: 'By Claim/Employee' reads the submitted claim; the rule reads the submitted category's limit.
        // References come first, so a claim the caller may not pick is unavailable, whoever owns it.
        var foreign = await cem.PostAsJsonAsync("/api/v1/expenses", new { claim = trip, category = meals, merchant = "Cafe", amount = 12 });
        Assert.Equal("""{"errors":[{"field":"claim","message":"The selected record is unavailable."}]}""", await foreign.Content.ReadAsStringAsync());
        var overLimit = await ada.PostAsJsonAsync("/api/v1/expenses", new { claim = trip, category = meals, merchant = "Steakhouse", amount = 140 });
        Assert.Equal(HttpStatusCode.BadRequest, overLimit.StatusCode);
        Assert.Contains("\"field\":\"amount\",\"message\":\"Amount is over the category limit\"", await overLimit.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        // A reference the caller may not pick is refused as unavailable before any rule reads it.
        var secret = await CreateAsync(ada, "categories", new { name = "Secret", limitPerItem = 1 });
        var hidden = await ada.PostAsJsonAsync("/api/v1/expenses", new { claim = trip, category = secret, merchant = "Bar", amount = 50 });
        Assert.Equal("""{"errors":[{"field":"category","message":"The selected record is unavailable."}]}""", await hidden.Content.ReadAsStringAsync());

        var dinner = await CreateAsync(ada, "expenses", new { claim = trip, category = meals, merchant = "Bistro", amount = 60 });
        await CreateAsync(ada, "expenses", new { claim = trip, category = travel, merchant = "Railway", amount = 900 });
        await CreateAsync(ada, "expenses", new { claim = visit, category = travel, merchant = "Taxi", amount = 30 });

        // Lists: the employee and the department's head see the lines, ordered by the claim's title; others see none.
        // Ties on the claim's title fall back to newest first.
        Assert.Equal(["Taxi", "Railway", "Bistro"], (await ListAsync(ada)).Select(item => item["merchant"]!.GetValue<string>()));
        Assert.Equal(3, (await ListAsync(bob)).Count);
        Assert.Empty(await ListAsync(cem));

        // '_paths' shows a related value only when the caller may read every record on the way.
        var adaSees = (await ListAsync(ada)).First(item => item["merchant"]!.GetValue<string>() == "Bistro");
        Assert.Equal("Berlin trip", adaSees["_paths"]!["Claim/Title"]!.GetValue<string>());
        Assert.Null(adaSees["_paths"]!["Claim/Department/Name"]);
        var bobSees = (await ListAsync(bob)).First(item => item["merchant"]!.GetValue<string>() == "Bistro");
        Assert.Equal("Sales", bobSees["_paths"]!["Claim/Department/Name"]!.GetValue<string>());
        Assert.Null(adaSees["_resolved"]);

        // '_actions' and the lock: the employee edits lines while the claim is a draft; the head only reads them.
        Assert.Equal(["Read", "Update"], Actions(adaSees));
        Assert.Equal(["Read"], Actions(bobSees));
        Assert.Equal(HttpStatusCode.OK, (await ada.PostAsync($"/api/v1/claims/{trip}/submit", null)).StatusCode);
        var locked = await ada.GetFromJsonAsync<JsonObject>($"/api/v1/expenses/{dinner}");
        Assert.Equal(["Read"], Actions(locked!));
        Assert.Equal(HttpStatusCode.Forbidden, (await ada.PatchAsJsonAsync($"/api/v1/expenses/{dinner}", new { amount = 50 })).StatusCode);

        // Search follows the path too.
        var found = await ada.GetFromJsonAsync<JsonObject>("/api/v1/expenses/_lookup?search=antwerp");
        Assert.Equal(["Taxi"], found!["items"]!.AsArray().Select(item => item!["label"]!.GetValue<string>()));
    }

    [Fact]
    public void APathThatCannotBeFollowedIsUnknownNotEmpty()
    {
        var expense = Model.Entities.Single(entity => entity.Name == "Expense");
        var titleIsEmpty = new ExpressionModel("Compare", "=", [Field("Claim", "Title"), new ExpressionModel("Null")]);
        var scope = new BeverRowScope(null, [], [], [new BeverScopeCondition(Model, expense, titleIsEmpty, null)]);

        Assert.False(scope.Allows(new JsonObject { ["id"] = "e1", ["_resolved"] = new JsonObject() }));
        Assert.True(scope.Allows(new JsonObject { ["id"] = "e1", ["_resolved"] = new JsonObject { ["Claim/Title"] = null } }));
    }

    private static string[] Actions(JsonObject record) =>
        record["_actions"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();

    private static async Task<List<JsonObject>> ListAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonArray>("/api/v1/expenses"))!.Select(item => item!.AsObject()).ToList();

    private static async Task<string> CreateAsync(HttpClient client, string route, object values)
    {
        var created = await client.PostAsJsonAsync($"/api/v1/{route}", values);
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        // The body is empty when the creator may not read the record, so the ID comes from the Location header.
        return created.Headers.Location!.OriginalString.Split('/')[^1];
    }

    private static EntityModel Entity(string name, List<FieldModel> fields) => new() { Name = name, Fields = fields };

    private static FieldModel Text(string name) => new() { Name = name, Type = new FieldTypeModel { Kind = "Primitive", Name = "Text" } };

    private static FieldModel Account(string name) => new() { Name = name, Type = new FieldTypeModel { Kind = "Relationship", Targets = ["Identity"], OnDelete = "Restrict", TargetKind = "SystemIdentity" } };

    private static FieldModel Reference(string target) => new() { Name = target, Type = new FieldTypeModel { Kind = "Relationship", Targets = [target], OnDelete = "Restrict", TargetKind = "Application" } };

    private static ReferencePathModel Path(params string[] segments) => new(segments);

    private static ExpressionModel Field(params string[] segments) => new("Field", path: Path(segments));

    private static ActionModel Action(string verb, string entity, params AuthorizationModel[] rules) => new() { Verb = verb, Entity = entity, Authorizations = [.. rules] };

    private static SourceSpan Span() => new(new SourceLocation("claims.bev", 1, 1), new SourceLocation("claims.bev", 1, 1));

    private static async Task<WebApplication> StartAsync()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bever-path-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(System.IO.Path.Combine(directory, "model.json"), JsonSerializer.Serialize(Model, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = directory, EnvironmentName = Environments.Development });
        builder.Services.AddSingleton<IBeverDatabaseProvider, InMemoryBeverDatabaseProvider>();
        builder.Services.AddSingleton<IBeverIdentityStore>(new InMemoryBeverIdentityStore());
        builder.Services.AddBever(options => options.ModelPath = "model.json");
        builder.Services.AddSingleton<IAntiforgery, AllowAntiforgery>();
        var app = builder.Build();
        app.UseAuthentication();
        app.MapBeverApi();
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        return app;
    }

    private static HttpClient Client(WebApplication app) =>
        new() { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };

    private static async Task<(HttpClient Client, string IdentityId)> RegisterAsync(WebApplication app, string email)
    {
        var client = Client(app);
        var registered = await client.PostAsJsonAsync("/api/v1/_identity/register", new { email, password = "correct horse battery staple" });
        return (client, (await registered.Content.ReadFromJsonAsync<JsonObject>())!["identity"]!["id"]!.GetValue<string>());
    }

    private sealed class AllowAntiforgery : IAntiforgery
    {
        public AntiforgeryTokenSet GetAndStoreTokens(HttpContext httpContext) => GetTokens(httpContext);

        public AntiforgeryTokenSet GetTokens(HttpContext httpContext) => new("token", "token", "__RequestVerificationToken", "X-CSRF-TOKEN");

        public Task<bool> IsRequestValidAsync(HttpContext httpContext) => Task.FromResult(true);

        public void SetCookieTokenAndHeader(HttpContext httpContext)
        {
        }

        public Task ValidateRequestAsync(HttpContext httpContext) => Task.CompletedTask;
    }
}
