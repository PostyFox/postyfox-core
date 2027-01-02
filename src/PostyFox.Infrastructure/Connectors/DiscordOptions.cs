namespace PostyFox.Infrastructure.Connectors;

public sealed class DiscordOptions
{
    public const string SectionName = "Discord";

    /// <summary>Where webhooks are called. Only changed to reach the mock in testing-platforms/discord-webhook.</summary>
    public string BaseUrl { get; set; } = "https://discord.com";
}
