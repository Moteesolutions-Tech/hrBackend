using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Motee.Api.Auth;

namespace Motee.Tests.Auth;

// A session lasts as long as the company said it does.
//
// .NET's token handler allows five minutes of clock skew unless told otherwise, and
// nothing anywhere says so. A company setting its timeout to fifteen minutes got
// twenty, and a device signed out somewhere else kept working for the difference -
// which makes the setting approximately true and the sign-out not a sign-out. Found by
// somebody with a stopwatch, not by any test.
public class TokenLifetimeTests
{
    private static readonly TimeSpan Tolerable = TimeSpan.FromMinutes(1);

    [Fact]
    public void ExpiryIsNotQuietlyExtendedByTheDefaultClockSkew()
    {
        ServiceCollection services = new();

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JwtSettings:SigningKey"] = "a-development-signing-key-long-enough-for-hmac",
            })
            .Build();

        services.AddSingleton(configuration);
        services.AddLogging();
        services.AddMoteeAuthentication(configuration);

        using ServiceProvider provider = services.BuildServiceProvider();

        JwtBearerOptions options = provider
            .GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme);

        Assert.True(options.TokenValidationParameters.ValidateLifetime);

        // A minute of drift between the servers that mint and validate these is
        // generous; five is a quarter of the shortest session the product offers.
        Assert.True(
            options.TokenValidationParameters.ClockSkew <= Tolerable,
            $"ClockSkew is {options.TokenValidationParameters.ClockSkew}, which is added to "
            + "every token's lifetime: a 15-minute session would really last "
            + $"{TimeSpan.FromMinutes(15) + options.TokenValidationParameters.ClockSkew}.");
    }
}
