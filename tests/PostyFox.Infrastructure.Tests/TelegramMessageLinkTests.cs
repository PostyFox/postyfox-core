using PostyFox.Infrastructure.Connectors;
using TL;
using Xunit;

namespace PostyFox.Infrastructure.Tests;

public class TelegramMessageLinkTests
{
    [Fact]
    public void Links_public_and_private_channels_but_not_basic_groups()
    {
        Assert.Equal("https://t.me/foxes/7", WTelegramGateway.MessageLink(new Channel { id = 5, username = "foxes" }, 7));
        Assert.Equal("https://t.me/c/5/7", WTelegramGateway.MessageLink(new Channel { id = 5 }, 7));
        Assert.Null(WTelegramGateway.MessageLink(new Chat { id = 5 }, 7));
    }
}
