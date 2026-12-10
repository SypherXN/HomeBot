using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HomeBot.Tests;

/// <summary>Deleting a meal plan entry/recipe attributes the linked calendar delete to the resolved actor.</summary>
public sealed class MealPlanningDeleteUndoTests : IDisposable
{
    private const ulong Actor = 4242;
    private readonly string _dbPath;
    private readonly ServiceProvider _services;
    private readonly MealPlanningService _meals;
    private readonly UndoService _undo;

    public MealPlanningDeleteUndoTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"homebot_mealdel_{Guid.NewGuid():N}.db");
        var sc = new ServiceCollection();
        sc.AddSingleton(_ => new DatabaseService(_dbPath));
        sc.AddSingleton<ConfigService>();
        sc.AddSingleton<UndoService>();
        sc.AddSingleton<BuyService>();
        sc.AddSingleton<CalendarService>();
        sc.AddSingleton<MealPlanningService>();
        _services = sc.BuildServiceProvider();
        _services.GetRequiredService<ConfigService>().Set("timezone", "UTC");
        _meals = _services.GetRequiredService<MealPlanningService>();
        _undo = _services.GetRequiredService<UndoService>();
    }

    public void Dispose()
    {
        _services.Dispose();
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { /* best-effort */ }
    }

    [Fact]
    public void DeletePlanEntry_attributes_linked_calendar_delete_to_actor()
    {
        var id = _meals.AddPlanEntry(
            new MealPlanEntryCreateModel { PlanDate = "2026-08-01", MealSlot = "dinner", CustomLabel = "Tacos", AddToCalendar = true },
            Actor);

        Assert.True(_meals.DeletePlanEntry(id, Actor));

        var last = _undo.GetLastAction(Actor);
        Assert.NotNull(last);
        Assert.Equal("delete", last!.Value.actionType);
        Assert.Equal("calendar", last.Value.entityType);
    }

    [Fact]
    public void DeletePlanEntry_without_actor_is_not_attributed()
    {
        var id = _meals.AddPlanEntry(
            new MealPlanEntryCreateModel { PlanDate = "2026-08-01", MealSlot = "dinner", CustomLabel = "Tacos", AddToCalendar = true },
            Actor);

        Assert.True(_meals.DeletePlanEntry(id, 0));
        Assert.Null(_undo.GetLastAction(Actor));
    }
}
