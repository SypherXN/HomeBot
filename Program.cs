using Discord;
using Discord.WebSocket;
using Discord.Interactions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using System.Globalization;
using System.Text.Json;

/// <summary>
/// Application entry point for the Discord bot.
/// Wires services, registers handlers, and routes interactions.
/// </summary>
class Program
{
    private DiscordSocketClient _client = null!;
    private InteractionService _interactions = null!;
    private IServiceProvider _services = null!;

    /// <summary>
    /// 0 until one-time Ready setup (module load + command registration) is in progress;
    /// Ready fires again on every gateway reconnect, and repeating setup would duplicate
    /// slash modules. Reset to 0 when setup throws so the next Ready can retry.
    /// </summary>
    private int _readyInitialized;

    /// <summary>
    /// 0 until modules are loaded or being loaded. Claimed atomically before
    /// <c>AddModulesAsync</c> and released if the load throws, so concurrent entry is
    /// impossible but a failed load is retried on the next Ready instead of being skipped.
    /// </summary>
    private int _modulesInitialized;

    /// <summary>
    /// Starts the bot process.
    /// </summary>
    static async Task Main() => await new Program().RunAsync();

    /// <summary>
    /// Configures the Discord client and keeps the process alive.
    /// </summary>
    public async Task RunAsync()
    {
        _services = ConfigureServices();

        var buyRecurringWorker = _services.GetRequiredService<BuyRecurringService>();
        _ = buyRecurringWorker.StartWorkerAsync();

        var googleSync = _services.GetRequiredService<GoogleCalendarSyncService>();
        _ = googleSync.StartWorkerAsync();

        // Construct Discord client before the API accepts traffic so DI never caches a null
        // DiscordSocketClient singleton and Web/API notifications can resolve the live socket.
        if (IsDiscordEnabled())
        {
            _client = new DiscordSocketClient(new DiscordSocketConfig
            {
                GatewayIntents = GatewayIntents.All
            });

            _interactions = new InteractionService(_client.Rest);
            _services.GetRequiredService<DiscordSocketHolder>().Client = _client;
        }

        var apiTask = StartApiAsync();

        if (!IsDiscordEnabled())
        {
            Console.WriteLine("ℹ️ Discord host disabled (set HOMEBOT_DISCORD_ENABLED=true to enable).");
            await apiTask;
            return;
        }

        // Notification workers start here, once, whenever Discord is enabled: they must keep
        // running even if the gateway never becomes Ready or command registration keeps
        // failing. Both loops gate Discord sends on ConnectionState.Connected and skip the
        // tick instead of sending into a dead socket.
        var reminderService = _services.GetRequiredService<ReminderService>();
        var budgetAlerts = _services.GetRequiredService<BudgetNotificationService>();
        _ = reminderService.StartAsync(); // fire and forget
        _ = budgetAlerts.StartAsync(); // fire and forget

        _client.Ready += OnReady;
        _client.InteractionCreated += HandleInteraction;

        await _client.LoginAsync(TokenType.Bot, GetToken());
        await _client.StartAsync();

        _client.Log += msg =>
        {
            Console.WriteLine(msg.ToString());
            return Task.CompletedTask;
        };

        // The API host must outlive the bot and never fail silently: awaiting it lets a
        // Kestrel fault or unexpected shutdown exit RunAsync so the supervisor restarts us.
        if (IsApiEnabled())
        {
            try
            {
                await apiTask;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"❌ API host failed: {ex}");
                throw;
            }

            Console.WriteLine("ℹ️ API host stopped; exiting so the service can restart.");
            return;
        }

        await Task.Delay(-1);
    }

    /// <summary>
    /// Registers all DI services used by commands and interaction handlers.
    /// </summary>
    private IServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection()
            .AddSingleton(_ => _client)
            .AddSingleton(_ => _interactions)
            .AddHomeBotDataServices()
            .AddSingleton<ReminderService>()
            .BuildServiceProvider();
        HouseholdIdentity.UseUsernameLookup(id =>
            services.GetRequiredService<DiscordGuildDirectoryService>().TryGetUsername(id));
        return services;
    }

    /// <summary>
    /// Runs after the bot connects and registers interaction modules.
    /// </summary>
    private async Task OnReady()
    {
        Console.WriteLine($"✅ HomeBot connected as {_client.CurrentUser}");

        // Ready re-fires on every reconnect; setup must run once, but a failure (e.g. a
        // transient Discord error while registering commands) must not leave the bot
        // half-initialised for the rest of the process lifetime.
        if (Interlocked.Exchange(ref _readyInitialized, 1) != 0)
            return;

        try
        {
            // Claim the module-load slot atomically so concurrent entry is impossible, and
            // give it back if the load throws so the next Ready retries registration instead
            // of running a bot with no slash commands.
            if (Interlocked.CompareExchange(ref _modulesInitialized, 1, 0) == 0)
            {
                try
                {
                    await _interactions.AddModulesAsync(typeof(Program).Assembly, _services);
                }
                catch
                {
                    Interlocked.Exchange(ref _modulesInitialized, 0);
                    throw;
                }
            }

            // Guild-only registration keeps slash command updates instant while developing.
            // Notification workers already run (started in RunAsync), so a failure here only
            // retries command registration on the next Ready; it cannot duplicate workers.
            var guildId = GetGuildId();
            await _interactions.RegisterCommandsToGuildAsync(guildId);
        }
        catch (Exception ex)
        {
            // Log and return rather than rethrow: resetting the flag is enough for the next
            // Ready to retry, and an unhandled throw here can escalate into a reconnect loop
            // that re-runs module discovery each time.
            Console.Error.WriteLine($"❌ HomeBot Ready setup failed (will retry on next reconnect): {ex}");
            Interlocked.Exchange(ref _readyInitialized, 0);
        }
    }

    /// <summary>
    /// Routes incoming interactions to either button handlers or slash command modules.
    /// </summary>
    private async Task HandleInteraction(SocketInteraction interaction)
    {
        using var scope = _services.CreateScope();

        var logger = scope.ServiceProvider.GetRequiredService<LoggingService>();
        var binding = scope.ServiceProvider.GetRequiredService<ChannelBindingService>();

        try
        {
            // Button components must be handled first to avoid interaction timeout.
            if (interaction is SocketMessageComponent component)
            {
                await HandleButton(component);
                return;
            }

            // --- ONLY AFTER BUTTONS ---
            var ctx = new SocketInteractionContext(_client, interaction);

            if (interaction is SocketSlashCommand slashCommand)
            {
                var commandName = slashCommand.Data.Name;
                var feature = CommandFeatureMap.GetFeature(commandName);

                if (feature != null)
                {
                    var expectedChannel = binding.GetChannel(feature);

                    if (expectedChannel.HasValue &&
                        ctx.Channel.Id != expectedChannel.Value)
                    {
                        await slashCommand.RespondAsync(
                            $"❌ This command can only be used in <#{expectedChannel.Value}>",
                            ephemeral: true
                        );
                        return;
                    }
                }
            }

            var result = await _interactions.ExecuteCommandAsync(ctx, _services);

            if (!result.IsSuccess)
            {
                logger.Error($"Command failed: {result.ErrorReason}");

                if (!interaction.HasResponded)
                {
                    await interaction.RespondAsync("❌ Command failed.", ephemeral: true);
                }
            }
        }
        catch (Exception ex)
        {
            logger.Exception(ex);

            if (!interaction.HasResponded)
            {
                await interaction.RespondAsync("❌ Unexpected error occurred.", ephemeral: true);
            }
        }
    }

    /// <summary>
    /// Handles button actions for buy, wishlist, money, and calendar UIs.
    /// </summary>
    private async Task HandleButton(SocketMessageComponent component)
    {
        await component.DeferAsync(); // ✅ fixes timeout

        using var scope = _services.CreateScope();

        var logger = scope.ServiceProvider.GetRequiredService<LoggingService>();
        var buyService = scope.ServiceProvider.GetRequiredService<BuyService>();
        var wishlistService = scope.ServiceProvider.GetRequiredService<WishlistService>();
        var moneyService = scope.ServiceProvider.GetRequiredService<MoneyService>();
        var calendarService = scope.ServiceProvider.GetRequiredService<CalendarService>();

        try
        {
            var customId = component.Data.CustomId;

            logger.Info($"Button clicked: {customId}");

            // ---------------- BUY ----------------

            if (customId.StartsWith("buy_complete_"))
            {
                var id = int.Parse(customId.Replace("buy_complete_", ""));
                buyService.CompleteItem(id, component.User.Id);

                var result = await BuyListDiscordPresentation.BuildBuyList(buyService);

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Embed = result.embed;
                    msg.Components = result.components;
                });

                return;
            }

            if (customId.StartsWith("buy_delete_"))
            {
                var id = int.Parse(customId.Replace("buy_delete_", ""));
                buyService.DeleteItem(id, component.User.Id);

                var result = await BuyListDiscordPresentation.BuildBuyList(buyService);

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Embed = result.embed;
                    msg.Components = result.components;
                });

                return;
            }

            if (customId.StartsWith("buy_page_"))
            {
                var page = int.Parse(customId.Replace("buy_page_", ""));

                var result = await BuyListDiscordPresentation.BuildBuyList(buyService, page: page);

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Embed = result.embed;
                    msg.Components = result.components;
                });

                return;
            }

            // ---------------- WISHLIST ----------------

            // --- WISHLIST COMPLETE ---
            if (customId.StartsWith("wishlist_complete_"))
            {
                var id = int.Parse(customId.Replace("wishlist_complete_", ""));
                wishlistService.MarkComplete(id, component.User.Id);

                var result = await WishlistListDiscordPresentation.BuildWishlist(wishlistService, page: 0);

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Embed = result.embed;
                    msg.Components = result.components;
                });

                return;
            }

            // --- WISHLIST DELETE ---
            if (customId.StartsWith("wishlist_delete_"))
            {
                var id = int.Parse(customId.Replace("wishlist_delete_", ""));
                wishlistService.DeleteItem(id, component.User.Id);

                var result = await WishlistListDiscordPresentation.BuildWishlist(wishlistService, page: 0);

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Embed = result.embed;
                    msg.Components = result.components;
                });

                return;
            }

            // --- WISHLIST PAGINATION ---
            if (customId.StartsWith("wishlist_page_"))
            {
                var page = int.Parse(customId.Replace("wishlist_page_", ""));

                var result = await WishlistListDiscordPresentation.BuildWishlist(wishlistService, page: page);

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Embed = result.embed;
                    msg.Components = result.components;
                });

                return;
            }

            // --- MONEY DELETE ---
            if (customId.StartsWith("money_delete_"))
            {
                var id = int.Parse(customId.Replace("money_delete_", ""));

                moneyService.DeleteTransaction(id, component.User.Id);

                var result = await MoneyDiscordPresentation.BuildTransactions(moneyService);

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Embed = result.embed;
                    msg.Components = result.components;
                });

                return;
            }

            // --- MONEY PAGINATION ---
            if (customId.StartsWith("money_page_"))
            {
                var page = int.Parse(customId.Replace("money_page_", ""));

                var result = await MoneyDiscordPresentation.BuildTransactions(moneyService, page);

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Embed = result.embed;
                    msg.Components = result.components;
                });

                return;
            }

            if (customId.StartsWith("calendar_complete_"))
            {
                var id = int.Parse(customId.Replace("calendar_complete_", ""));
                calendarService.CompleteItem(id, component.User.Id);

                var result = await CalendarListDiscordPresentation.BuildList(calendarService);

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Embed = result.embed;
                    msg.Components = result.components;
                });

                return;
            }

            if (customId.StartsWith("calendar_delete_"))
            {
                var id = int.Parse(customId.Replace("calendar_delete_", ""));
                calendarService.DeleteItem(id, component.User.Id);

                var result = await CalendarListDiscordPresentation.BuildList(calendarService);

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Embed = result.embed;
                    msg.Components = result.components;
                });

                return;
            }

            if (customId.StartsWith("calendar_page_"))
            {
                var page = int.Parse(customId.Replace("calendar_page_", ""));

                var result = await CalendarListDiscordPresentation.BuildList(calendarService, page);

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Embed = result.embed;
                    msg.Components = result.components;
                });

                return;
            }

            if (customId.StartsWith("calendar_today_page_"))
            {
                var page = int.Parse(customId.Replace("calendar_today_page_", ""));

                var result = await CalendarListDiscordPresentation.BuildToday(calendarService, null, page);

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Embed = result.embed;
                    msg.Components = result.components;
                });

                return;
            }

            if (customId.StartsWith("calendar_upcoming_page_"))
            {
                var page = int.Parse(customId.Replace("calendar_upcoming_page_", ""));

                var result = await CalendarListDiscordPresentation.BuildUpcoming(calendarService, null, page);

                await component.ModifyOriginalResponseAsync(msg =>
                {
                    msg.Embed = result.embed;
                    msg.Components = result.components;
                });

                return;
            }

            if (customId.StartsWith("calrst-", StringComparison.Ordinal))
            {
                var parts = customId.Split('-', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 5 &&
                    parts[0] == "calrst" &&
                    (parts[1] == "t" || parts[1] == "u") &&
                    int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rstPage) &&
                    int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var calId) &&
                    long.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix))
                {
                    var iso = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString(
                        "yyyy-MM-ddTHH:mm:ssZ",
                        CultureInfo.InvariantCulture);

                    try
                    {
                        var cleared = calendarService.ClearRecurrenceInstance(calId, iso, component.User.Id);
                        if (!cleared)
                        {
                            await component.FollowupAsync(
                                "ℹ️ Nothing to reset for that occurrence (no per-instance row).",
                                ephemeral: true);
                            return;
                        }

                        var refreshed = parts[1] == "t"
                            ? await CalendarListDiscordPresentation.BuildToday(calendarService, null, rstPage)
                            : await CalendarListDiscordPresentation.BuildUpcoming(calendarService, null, rstPage);

                        await component.ModifyOriginalResponseAsync(msg =>
                        {
                            msg.Embed = refreshed.embed;
                            msg.Components = refreshed.components;
                        });
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                    {
                        await component.FollowupAsync($"❌ {ex.Message}", ephemeral: true);
                    }

                    return;
                }
            }
        }
        catch (Exception ex)
        {
            logger.Exception(ex);

            await component.FollowupAsync(
                "❌ Error processing action.",
                ephemeral: true
            );
        }
    }

    /// <summary>
    /// Reads the Discord bot token from environment variables.
    /// </summary>
    private string GetToken()
    {
        var token = Environment.GetEnvironmentVariable("DISCORD_TOKEN");

        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("DISCORD_TOKEN environment variable is missing or invalid.");

        return token;
    }

    /// <summary>
    /// Reads the target guild id from environment variables.
    /// </summary>
    private ulong GetGuildId()
    {
        var raw = Environment.GetEnvironmentVariable("DISCORD_GUILD_ID");

        if (string.IsNullOrWhiteSpace(raw) || !ulong.TryParse(raw, out var guildId))
            throw new InvalidOperationException("DISCORD_GUILD_ID environment variable is missing or invalid.");

        return guildId;
    }

    /// <summary>
    /// Starts the web API host in the same process as the bot.
    /// </summary>
    private async Task StartApiAsync()
    {
        if (!IsApiEnabled())
        {
            Console.WriteLine("ℹ️ API host disabled (set HOMEBOT_API_ENABLED=true to enable).");
            return;
        }

        var builder = WebApplication.CreateBuilder();
        var apiToken = Environment.GetEnvironmentVariable("HOMEBOT_API_TOKEN") ?? "";

        HomeBotApiHost.ValidateAuthEnvironmentForHosting(builder.Environment);
        HomeBotApiHost.LogOperationalWarnings();
        HomeBotApiHost.AddApiCors(builder);
        builder.AddPhase3Services();

        var app = builder.Build();
        HomeBotApiHost.Configure(app, _services, apiToken);

        var apiUrl = Environment.GetEnvironmentVariable("HOMEBOT_API_URL") ?? "http://0.0.0.0:5050";
        Console.WriteLine($"🌐 API listening on {apiUrl}");
        await app.RunAsync(apiUrl);
    }

    private bool IsApiEnabled()
    {
        var raw = Environment.GetEnvironmentVariable("HOMEBOT_API_ENABLED");
        return string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsDiscordEnabled()
    {
        var raw = Environment.GetEnvironmentVariable("HOMEBOT_DISCORD_ENABLED");
        return !string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase);
    }

}