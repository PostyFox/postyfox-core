using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PostyFox.Infrastructure.Connectors;
using Xunit;

namespace PostyFox.Infrastructure.Tests;

public class HttpConnectorRegistrationTests
{
    /// <summary>HttpClient's default 100s limit would cut a delivery short of DeliveryTimeoutSeconds.</summary>
    [Fact]
    public void Registered_client_leaves_timeouts_to_the_connector()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();

        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(HttpConnector));

        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
    }
}
