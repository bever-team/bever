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

// 'When' conditions on action rules, end to end over HTTP.
public sealed class BeverWhenTests
{
    private static readonly IdentityModel Identity = new(true, ["Login", "Logout", "Session", "Register"], new IdentitySummaryModel("Email"), [new IdentitySystemTargetModel("Identity", "SystemIdentity", new IdentityLookupModel("IdLabel", true, false))]);

    // The employee edits a claim only while it is a draft; Finance sees claims once submitted and edits only large ones;
    // anyone may read submitted claims.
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
                    new FieldModel { Name = "Amount", Type = new FieldTypeModel { Kind = "Primitive", Name = "Money", Nullable = true } },
                    new FieldModel { Name = "Status", Type = new FieldTypeModel("State", null, false, [], new[] { "Draft", "Submitted" }.Select(name => new EnumOptionModel(name, null)).ToList(), []), DefaultValue = new LiteralValueModel("Identifier", "Draft") }
                ]
            }
        ],
        Actions =
        [
            new ActionModel { Verb = "Create", Entity = "Claim", Authorizations = [Owner()] },
            new ActionModel { Verb = "Read", Entity = "Claim", Authorizations = [Owner(), Finance(Status("!=", "Draft")), new AuthorizationModel("Anyone", null, null, Status("=", "Submitted"))] },
            new ActionModel { Verb = "Update", Entity = "Claim", Authorizations = [Owner(Status("=", "Draft")), Finance(new ExpressionModel("Compare", ">", [Field("Amount"), new ExpressionModel("Literal", literal: new LiteralValueModel("Decimal", 100m))]))] },
            new ActionModel { Verb = "Delete", Entity = "Claim", Authorizations = [Owner(Status("=", "Draft"))] },
            new ActionModel { Verb = "Transition", Entity = "Claim", Name = "Submit", Authorizations = [Owner()], Transition = new TransitionModel(new ReferencePathModel(["Status"]), ["Draft"], "Submitted") }
        ]
    };

    [Fact]
    public async Task TheEmployeeChangesAClaimOnlyWhileItIsADraft()
    {
        var (app, _) = await StartAsync();
        await using var _app = app;
        var (ada, adaId) = await RegisterAsync(app, "ada@example.com");
        var id = await CreateAsync(ada, "Taxi", adaId);

        Assert.Equal(HttpStatusCode.OK, (await ada.PatchAsJsonAsync($"/api/v1/claims/{id}", new { title = "Taxi to the airport" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ada.PostAsync($"/api/v1/claims/{id}/submit", null)).StatusCode);

        var edit = await ada.PatchAsJsonAsync($"/api/v1/claims/{id}", new { title = "Changed after submitting" });
        Assert.Equal(HttpStatusCode.Forbidden, edit.StatusCode);
        Assert.Equal(string.Empty, await edit.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await ada.DeleteAsync($"/api/v1/claims/{id}")).StatusCode);
        Assert.Equal("Taxi to the airport", (await ada.GetFromJsonAsync<JsonObject>($"/api/v1/claims/{id}"))!["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task ConditionsFilterListsLookupsAndSingleRecords()
    {
        var (app, store) = await StartAsync();
        await using var _app = app;
        var (ada, adaId) = await RegisterAsync(app, "ada@example.com");
        var (bob, bobId) = await RegisterAsync(app, "bob@example.com");
        store.AddRole(bobId, "Finance");
        var draft = await CreateAsync(ada, "Hotel", adaId);
        var submitted = await CreateAsync(ada, "Train", adaId);
        await ada.PostAsync($"/api/v1/claims/{submitted}/submit", null);
        using var anonymous = Client(app);

        Assert.Equal(["Hotel", "Train"], await TitlesAsync(ada, "/api/v1/claims"));
        Assert.Equal(["Train"], await TitlesAsync(bob, "/api/v1/claims"));
        Assert.Equal(["Train"], await TitlesAsync(anonymous, "/api/v1/claims"));
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.GetAsync($"/api/v1/claims/{draft}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync($"/api/v1/claims/{submitted}")).StatusCode);

        var lookup = await bob.GetFromJsonAsync<JsonObject>("/api/v1/claims/_lookup");
        Assert.Equal(["Train"], lookup!["items"]!.AsArray().Select(item => item!["label"]!.GetValue<string>()));
        var hydrated = await bob.PostAsJsonAsync("/api/v1/claims/_lookup/hydrate", new { ids = new[] { draft, submitted } });
        Assert.Equal([submitted], (await hydrated.Content.ReadFromJsonAsync<JsonObject>())!["items"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()));
    }

    [Fact]
    public async Task AnEmptyFieldMakesTheConditionUnknownAndDenies()
    {
        var (app, store) = await StartAsync();
        await using var _app = app;
        var (ada, adaId) = await RegisterAsync(app, "ada@example.com");
        var (bob, bobId) = await RegisterAsync(app, "bob@example.com");
        store.AddRole(bobId, "Finance");
        var noAmount = await CreateAsync(ada, "Lunch", adaId);
        var large = await CreateAsync(ada, "Flight", adaId, 450m);
        var small = await CreateAsync(ada, "Coffee", adaId, 4m);

        Assert.Equal(HttpStatusCode.Forbidden, (await bob.PatchAsJsonAsync($"/api/v1/claims/{noAmount}", new { title = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.PatchAsJsonAsync($"/api/v1/claims/{small}", new { title = "x" })).StatusCode);
        // Finance may change the draft but not read it yet, so the update answers 204 with no body.
        Assert.Equal(HttpStatusCode.NoContent, (await bob.PatchAsJsonAsync($"/api/v1/claims/{large}", new { title = "Flight to Lisbon" })).StatusCode);
    }

    private static AuthorizationModel Owner(ExpressionModel? condition = null) => new("Path", new ReferencePathModel(["Employee"]), null, condition);

    private static AuthorizationModel Finance(ExpressionModel condition) => new("Role", null, "Finance", condition);

    private static ExpressionModel Field(string name) => new("Field", path: new ReferencePathModel([name]));

    private static ExpressionModel Status(string op, string state) =>
        new("Compare", op, [Field("Status"), new ExpressionModel("Literal", literal: new LiteralValueModel("Identifier", state))]);

    private static async Task<string> CreateAsync(HttpClient client, string title, string employee, decimal? amount = null)
    {
        var created = await client.PostAsJsonAsync("/api/v1/claims", new { title, employee, amount });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
    }

    private static async Task<string[]> TitlesAsync(HttpClient client, string route) =>
        (await client.GetFromJsonAsync<JsonArray>(route))!.Select(item => item!["title"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();

    private static async Task<(WebApplication App, InMemoryBeverIdentityStore Store)> StartAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "bever-when-tests", Guid.NewGuid().ToString("N"));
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
