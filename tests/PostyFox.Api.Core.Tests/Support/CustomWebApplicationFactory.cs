using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Neillans.Adapters.Secrets.Core;
using Neillans.Adapters.Secrets.InMemory;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Messaging;
using PostyFox.Domain.Entities;
using PostyFox.Infrastructure.Persistence;

namespace PostyFox.Api.Core.Tests.Support;

public sealed class FakeObjectStore : IObjectStore
{
    public Task PutAsync(string c, string k, Stream s, string ct, CancellationToken t = default) => Task.CompletedTask;
    public Task PutTextAsync(string c, string k, string content, string ct = "text/plain", CancellationToken t = default) => Task.CompletedTask;
    public Task<Stream> GetAsync(string c, string k, CancellationToken t = default) => Task.FromResult<Stream>(new MemoryStream());
    public Task<string> GetTextAsync(string c, string k, CancellationToken t = default) => Task.FromResult("");
    public Task<bool> ExistsAsync(string c, string k, CancellationToken t = default) => Task.FromResult(false);
    public IAsyncEnumerable<StoredObject> ListAsync(string c, CancellationToken t = default) => AsyncEnumerable.Empty<StoredObject>();
    public Task DeleteAsync(string c, string k, CancellationToken t = default) => Task.CompletedTask;
}

public sealed class FakeBus : IMessageBus
{
    public ConcurrentBag<object> Messages { get; } = new();
    public Task PublishAsync<T>(T message, TimeSpan? delay = null, CancellationToken ct = default) where T : class
    { Messages.Add(message); return Task.CompletedTask; }
}

public sealed record SentEmail(string To, string Subject, string Body);

public sealed class FakeEmailSender : IEmailSender
{
    public ConcurrentBag<SentEmail> Sent { get; } = new();
    public Task SendAsync(string to, string subject, string bodyText, CancellationToken ct = default)
    { Sent.Add(new SentEmail(to, subject, bodyText)); return Task.CompletedTask; }
}

public sealed class FakeAvatarProvider : IAvatarProvider
{
    public const string EmailWithAvatar = "has-avatar@example.com";
    public static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47];
    public ConcurrentBag<(string Email, int Size)> Requests { get; } = new();

    public Task<AvatarImage?> GetAsync(string email, int size, CancellationToken ct = default)
    {
        Requests.Add((email, size));
        return Task.FromResult(email == EmailWithAvatar ? new AvatarImage(Png, "image/png") : null);
    }
}

public class CustomWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    public bool DevMode { get; init; } = true;
    public bool DevAdmin { get; init; }
    public int? RateLimitPermits { get; init; }
    public long? MediaMaxUploadSizeBytes { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        _connection.Open();

        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["ApplyMigrations"] = "false",
                ["SeedServiceDefinitions"] = "false",
                ["Auth:DevMode"] = DevMode ? "true" : "false",
                ["Auth:DevUserId"] = "dev-user"
            };
            if (DevAdmin) settings["Auth:DevRoles:0"] = "postyfox-admin";
            if (RateLimitPermits is { } permits)
            {
                settings["RateLimit:PermitsPerWindow"] = permits.ToString();
                settings["RateLimit:WindowSeconds"] = "60";
            }
            if (MediaMaxUploadSizeBytes is { } maxUpload)
                settings["Media:MaxUploadSizeBytes"] = maxUpload.ToString();
            cfg.AddInMemoryCollection(settings);
        });

        builder.ConfigureTestServices(services =>
        {
            RemoveEfCore(services);
            Remove<IObjectStore>(services);
            Remove<IMessageBus>(services);
            Remove<ISecretsProvider>(services);
            Remove<IEmailSender>(services);
            Remove<IAvatarProvider>(services);

            services.AddDbContext<AppDbContext>(o => o.UseSqlite(_connection));
            services.AddSingleton<IObjectStore, FakeObjectStore>();
            services.AddSingleton<IMessageBus, FakeBus>();
            services.AddInMemorySecretsProvider();
            services.AddSingleton<IEmailSender, FakeEmailSender>();
            services.AddSingleton<IAvatarProvider, FakeAvatarProvider>();
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        if (!db.ServiceDefinitions.Any())
        {
            db.ServiceDefinitions.Add(new ServiceDefinition
            {
                Id = "DiscordWH", Name = "Discord Web Hook", Platform = "DiscordWH", Enabled = true,
                ConfigSchema = "{\"Webhook\":\"\"}"
            });
            db.ServiceDefinitions.Add(new ServiceDefinition
            {
                Id = "BlueSky", Name = "BlueSky", Platform = "BlueSky", Enabled = true,
                ConfigSchema = "{}"
            });
            db.ServiceDefinitions.Add(new ServiceDefinition
            {
                Id = "FurAffinity", Name = "FurAffinity", Platform = "FurAffinity", Enabled = true,
                ConfigSchema = "{}"
            });
            db.ServiceDefinitions.Add(new ServiceDefinition
            {
                Id = "Toyhouse", Name = "Toyhouse", Platform = "Toyhouse", Enabled = true,
                ConfigSchema = "{}"
            });
            db.ServiceDefinitions.Add(new ServiceDefinition
            {
                Id = "X", Name = "X", Platform = "X", Enabled = true,
                ConfigSchema = "{}"
            });
            db.ServiceDefinitions.Add(new ServiceDefinition
            {
                Id = "Kofi", Name = "Ko-fi", Platform = "Kofi", Enabled = true,
                ConfigSchema = "{}"
            });
            db.ServiceDefinitions.Add(new ServiceDefinition
            {
                Id = "Artconomy", Name = "Artconomy", Platform = "Artconomy", Enabled = true,
                ConfigSchema = "{}"
            });
            db.ServiceDefinitions.Add(new ServiceDefinition
            {
                Id = "SoFurry", Name = "SoFurry", Platform = "SoFurry", Enabled = true,
                ConfigSchema = "{}"
            });
            db.ServiceDefinitions.Add(new ServiceDefinition
            {
                Id = "DeviantArt", Name = "DeviantArt", Platform = "DeviantArt", Enabled = true,
                ConfigSchema = "{}"
            });
            db.ServiceDefinitions.Add(new ServiceDefinition
            {
                Id = "Inkbunny", Name = "Inkbunny", Platform = "Inkbunny", Enabled = true,
                ConfigSchema = "{}"
            });
            db.ServiceDefinitions.Add(new ServiceDefinition
            {
                Id = "LinkedIn", Name = "LinkedIn", Platform = "LinkedIn", Enabled = true,
                ConfigSchema = "{}"
            });
            db.ServiceDefinitions.Add(new ServiceDefinition
            {
                Id = "Studiofed", Name = "Studiofed", Platform = "Studiofed", Enabled = true,
                ConfigSchema = "{}"
            });
            db.ServiceDefinitions.Add(new ServiceDefinition
            {
                Id = "Mastodon", Name = "Mastodon", Platform = "Mastodon", Enabled = true,
                ConfigSchema = "{\"InstanceUrl\":\"\"}"
            });
            db.SaveChanges();
        }
        return host;
    }

    private static void Remove<T>(IServiceCollection services)
    {
        foreach (var d in services.Where(x => x.ServiceType == typeof(T)).ToList())
            services.Remove(d);
    }

    /// <summary>
    /// Removes every EF Core registration tied to <see cref="AppDbContext"/> (context, options,
    /// and the provider-carrying options configuration) so a different provider can be registered.
    /// </summary>
    private static void RemoveEfCore(IServiceCollection services)
    {
        var toRemove = services.Where(d =>
            d.ServiceType == typeof(AppDbContext) ||
            d.ServiceType == typeof(DbContextOptions) ||
            (d.ServiceType.IsGenericType &&
             d.ServiceType.GetGenericArguments() is [var arg] && arg == typeof(AppDbContext)))
            .ToList();
        foreach (var d in toRemove) services.Remove(d);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) _connection.Dispose();
    }
}
