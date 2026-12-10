using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HomeBot.Tests;

public sealed class MealPlanningDeleteApiTests : IDisposable
{
    private const long Actor = 300001;
    private const long OtherActor = 300002;
    private const string Date = "2026-08-01";
    private const string JwtSecretEnv = "HOMEBOT_WEB_JWT_SECRET";
    private readonly string? _originalSecret = Environment.GetEnvironmentVariable(JwtSecretEnv);

    public MealPlanningDeleteApiTests() =>
        Environment.SetEnvironmentVariable(JwtSecretEnv, "meal-delete-api-test-secret-at-least-32-bytes");

    public void Dispose() => Environment.SetEnvironmentVariable(JwtSecretEnv, _originalSecret);

    [Fact]
    public async Task DeleteRecipe_attributes_every_linked_calendar_delete_to_verified_actor()
    {
        using var host = new HomeBotIntegrationTestHost();
        var meals = host.Services.GetRequiredService<MealPlanningService>();
        var recipe = meals.CreateRecipe(new MealRecipeCreateModel { Name = "Tacos" });
        foreach (var slot in new[] { "lunch", "dinner" })
        {
            meals.AddPlanEntry(new MealPlanEntryCreateModel
            {
                PlanDate = Date, MealSlot = slot, RecipeId = recipe, AddToCalendar = true
            }, OtherActor);
        }
        var calendarIds = meals.GetPlan(Date, Date).Select(entry => Assert.IsType<int>(entry.CalendarItemId)).ToArray();
        Assert.Equal(2, calendarIds.Distinct().Count());

        using var request = await DeleteRequest(host, $"/api/meals/recipes/{recipe}", jwt: true);
        using var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(meals.GetPlan(Date, Date));
        Assert.DoesNotContain(meals.ListRecipes(), row => row.Id == recipe);
        foreach (var id in calendarIds)
            AssertCalendarDeleted(host, id, Actor);
    }

    [Theory]
    [InlineData(true, null, Actor)]
    [InlineData(true, "300001", Actor)]
    [InlineData(true, "300002", 0L)]
    [InlineData(false, "300002", OtherActor)]
    [InlineData(false, null, 0L)]
    public async Task DeletePlanEntry_attributes_calendar_delete_from_request(bool jwt, string? queryActor, long expectedActor)
    {
        using var host = new HomeBotIntegrationTestHost();
        var meals = host.Services.GetRequiredService<MealPlanningService>();
        var entry = meals.AddPlanEntry(new MealPlanEntryCreateModel
        {
            PlanDate = Date, MealSlot = "dinner", CustomLabel = "Tacos", AddToCalendar = true
        }, Actor);
        var calendarId = Assert.IsType<int>(Assert.Single(meals.GetPlan(Date, Date)).CalendarItemId);
        var query = queryActor is null ? "" : $"?actorUserId={queryActor}";

        using var request = await DeleteRequest(host, $"/api/meals/plan/{entry}{query}", jwt);
        using var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(meals.GetPlan(Date, Date));
        AssertCalendarDeleted(host, calendarId, expectedActor);
    }

    private static async Task<HttpRequestMessage> DeleteRequest(HomeBotIntegrationTestHost host, string path, bool jwt)
    {
        var token = HomeBotIntegrationTestHost.DefaultToken;
        if (jwt)
        {
            const string username = "meal-delete-user";
            const string password = "password1x";
            Assert.Null(host.Services.GetRequiredService<WebAuthService>().TryInsertWebUser(username, password, "300001"));
            using var login = await host.Client.PostAsJsonAsync("/api/auth/login", new { username, password });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
        }
        return new HttpRequestMessage(HttpMethod.Delete, path)
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
        };
    }

    private static void AssertCalendarDeleted(HomeBotIntegrationTestHost host, int calendarId, long expectedActor)
    {
        using var conn = host.Services.GetRequiredService<DatabaseService>().GetConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.Parameters.AddWithValue("$id", calendarId);
        cmd.CommandText = "SELECT COUNT(*) FROM CalendarItems WHERE Id = $id";
        Assert.Equal(0L, cmd.ExecuteScalar());
        cmd.CommandText = "SELECT UserId FROM ActionLog WHERE EntityType = 'calendar' AND ActionType = 'delete' AND EntityId = $id";
        using var rows = cmd.ExecuteReader();
        Assert.True(rows.Read());
        Assert.Equal(expectedActor, rows.GetInt64(0));
        Assert.False(rows.Read());
    }
}
