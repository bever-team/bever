using System.Net;
using System.Net.Http.Json;
using System.Text;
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

// State fields change only through named transitions, end to end over HTTP.
public sealed class BeverTransitionTests
{
    private static readonly IdentityModel Identity = new(true, ["Login", "Logout", "Session", "Register"], new IdentitySummaryModel("Email"), [new IdentitySystemTargetModel("Identity", "SystemIdentity", new IdentityLookupModel("IdLabel", true, false))]);

    private static readonly FieldTypeModel StatusType = new("State", null, false, [], new[] { "Draft", "Submitted", "Approved", "Rejected" }.Select(name => new EnumOptionModel(name, null)).ToList(), []);

    // The employee files and submits; Finance approves or rejects. A claim must be named before it leaves Draft.
    private static readonly BeverModel Model = new()
    {
        BeverLanguageVersion = BeverModel.LanguageVersion,
        SemanticModelVersion = BeverModel.ModelVersion,
        Identity = Identity,
        Roles = [new RoleModel { Name = "Finance" }],
        Entities =
        [
            new EntityModel
            {
                Name = "Claim",
                Fields =
                [
                    new FieldModel { Name = "Title", Type = new FieldTypeModel { Kind = "Primitive", Name = "Text" } },
                    new FieldModel { Name = "Employee", Type = new FieldTypeModel { Kind = "Relationship", Targets = ["Identity"], OnDelete = "Restrict", TargetKind = "SystemIdentity" } },
                    new FieldModel { Name = "Status", Type = StatusType, DefaultValue = new LiteralValueModel("Identifier", "Draft") }
                ],
                Rules =
                [
                    new RuleModel(
                        new ExpressionModel("Or", operands:
                        [
                            new ExpressionModel("Compare", "=", [Field("Status"), new ExpressionModel("Literal", literal: new LiteralValueModel("Identifier", "Draft"))]),
                            new ExpressionModel("Compare", "!=", [Field("Title"), new ExpressionModel("Literal", literal: new LiteralValueModel("Text", "Untitled"))])
                        ]),
                        "Name the claim before submitting it",
                        new SourceSpan(new SourceLocation("claims.bev", 1, 1), new SourceLocation("claims.bev", 1, 1)))
                ]
            }
        ],
        Actions =
        [
            new ActionModel { Verb = "Create", Entity = "Claim", Authorizations = [Owner] },
            new ActionModel { Verb = "Read", Entity = "Claim", Authorizations = [Owner, Finance] },
            new ActionModel { Verb = "Update", Entity = "Claim", Authorizations = [Owner] },
            Transition("Submit", ["Draft", "Rejected"], "Submitted", Owner),
            Transition("Approve", ["Submitted"], "Approved", Finance),
            Transition("Reject", ["Submitted"], "Rejected", Finance)
        ]
    };

    private static AuthorizationModel Owner => new("Path", new ReferencePathModel(["Employee"]));

    private static AuthorizationModel Finance => new("Role", null, "Finance");

    [Fact]
    public async Task ClaimsMoveOnlyThroughTheirTransitionsAndByTheirSubjects()
    {
        var (app, store) = await StartAsync();
        await using var _ = app;
        var (ada, adaId) = await RegisterAsync(app, "ada@example.com");
        var (bob, bobId) = await RegisterAsync(app, "bob@example.com");
        store.AddRole(bobId, "Finance");
        var claim = await CreateAsync(ada, "Train tickets", adaId);
        Assert.Equal("Draft", claim["status"]!.GetValue<string>());
        var id = claim["id"]!.GetValue<string>();

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(bob, $"/api/v1/claims/{id}/submit")).StatusCode);
        var submitted = await PostAsync(ada, $"/api/v1/claims/{id}/submit");
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var record = (await submitted.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(("Submitted", adaId), (record["status"]!.GetValue<string>(), record["modifiedBy"]!.GetValue<string>()));

        var again = await PostAsync(ada, $"/api/v1/claims/{id}/submit");
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        var error = (await again.Content.ReadFromJsonAsync<JsonObject>())!["error"]!;
        Assert.Equal("InvalidTransition", error["code"]!.GetValue<string>());
        Assert.Equal("Submit needs the record to be Draft or Rejected, not Submitted.", error["message"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(ada, $"/api/v1/claims/{id}/approve")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(bob, $"/api/v1/claims/{id}/reject")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(ada, $"/api/v1/claims/{id}/submit")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(bob, $"/api/v1/claims/{id}/approve")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(bob, $"/api/v1/claims/{id}/reject")).StatusCode);
        Assert.Equal("Approved", (await ada.GetFromJsonAsync<JsonObject>($"/api/v1/claims/{id}"))!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task RequestsCannotWriteTheStateField()
    {
        var (app, _) = await StartAsync();
        await using var __ = app;
        var (ada, adaId) = await RegisterAsync(app, "ada@example.com");
        var id = (await CreateAsync(ada, "Hotel", adaId))["id"]!.GetValue<string>();

        var created = await ada.PostAsJsonAsync("/api/v1/claims", new { title = "Taxi", employee = adaId, status = "Draft" });
        var patched = await ada.PatchAsJsonAsync($"/api/v1/claims/{id}", new { status = "Approved" });

        Assert.Equal(HttpStatusCode.BadRequest, created.StatusCode);
        Assert.Contains("only through its transitions", await created.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, patched.StatusCode);
        Assert.Equal("Draft", (await ada.GetFromJsonAsync<JsonObject>($"/api/v1/claims/{id}"))!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task TransitionsCheckRulesAgainstTheResultAndTakeNoInput()
    {
        var (app, _) = await StartAsync();
        await using var __ = app;
        var (ada, adaId) = await RegisterAsync(app, "ada@example.com");
        var id = (await CreateAsync(ada, "Untitled", adaId))["id"]!.GetValue<string>();

        var refused = await PostAsync(ada, $"/api/v1/claims/{id}/submit");
        var withInput = await ada.PostAsync($"/api/v1/claims/{id}/submit", new StringContent("""{ "status": "Approved" }""", Encoding.UTF8, "application/json"));
        using var anonymous = Client(app);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("Name the claim before submitting it", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, withInput.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ada.PostAsync($"/api/v1/claims/{id}/submit", new StringContent("submit", Encoding.UTF8, "text/plain"))).StatusCode);
        Assert.Equal("Draft", (await ada.GetFromJsonAsync<JsonObject>($"/api/v1/claims/{id}"))!["status"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(ada, "/api/v1/claims/missing/submit")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(anonymous, $"/api/v1/claims/{id}/submit")).StatusCode);
    }

    [Fact]
    public async Task TheGuardedWriteRefusesARecordThatLeftItsState()
    {
        var provider = new InMemoryBeverDatabaseProvider();
        var entity = new BeverEntityContext(Model.Entities[0], "claims");
        var id = (await provider.CreateAsync(entity, new JsonObject { ["title"] = "Taxi", ["status"] = "Approved" }, default))["id"]!.GetValue<string>();

        Assert.Null(await provider.TransitionAsync(entity, id, "Status", ["Submitted"], new JsonObject { ["status"] = "Rejected" }, default));
        Assert.Equal("Draft", (await provider.TransitionAsync(entity, id, "Status", ["Approved"], new JsonObject { ["status"] = "Draft" }, default))!["status"]!.GetValue<string>());
    }

    private static ExpressionModel Field(string name) => new("Field", path: new ReferencePathModel([name]));

    private static ActionModel Transition(string name, string[] from, string to, AuthorizationModel by) =>
        new() { Verb = "Transition", Entity = "Claim", Name = name, Authorizations = [by], Transition = new TransitionModel(new ReferencePathModel(["Status"]), from, to) };

    // Transitions take no body or '{}'; alternate between the two so both stay accepted.
    private static int posts;

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string route) =>
        client.PostAsync(route, Interlocked.Increment(ref posts) % 2 == 0 ? null : new StringContent("{}", Encoding.UTF8, "application/json"));

    private static async Task<JsonObject> CreateAsync(HttpClient client, string title, string employee)
    {
        var created = await client.PostAsJsonAsync("/api/v1/claims", new { title, employee });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await created.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    private static async Task<(WebApplication App, InMemoryBeverIdentityStore Store)> StartAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bever-transition-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "model.json"), JsonSerializer.Serialize(Model, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        var store = new InMemoryBeverIdentityStore();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = directory, EnvironmentName = Environments.Development });
        builder.Services.AddSingleton<IBeverDatabaseProvider, InMemoryBeverDatabaseProvider>();
        builder.Services.AddSingleton<IBeverIdentityStore>(store);
        builder.Services.AddBever(options => options.ModelPath = "model.json");
        builder.Services.AddSingleton<IAntiforgery, AllowAntiforgery>();
        var app = builder.Build();
        app.UseAuthentication();
        app.MapBeverApi();
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        return (app, store);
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
