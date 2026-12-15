using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NexDDD.Samples.Trading.Application;

namespace NexDDD.Database.Tests;

/// <summary>仅在测试进程内签发短时票据，核对主体识别和实际交易授权。</summary>
public sealed partial class TradingTests
{
    [DatabaseFact]
    public async Task TradingApiRequiresTrustedActorAndAccountGrant()
    {
        await using var app = TradingApi.Create(["--urls", "http://127.0.0.1:0"], TestDatabase.Configure);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var payment = new PostPayment(11, "P", "M", "HTTP", 100);
        client.DefaultRequestHeaders.Add("actor_kind", "System");
        Assert.Equal("Anonymous", await client.GetStringAsync("/actor"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/payments", payment)).StatusCode);
        var protector = app.Services.GetRequiredService<IOptionsMonitor<BearerTokenOptions>>()
            .Get(BearerTokenDefaults.AuthenticationScheme).BearerTokenProtector;
        foreach (var kind in new[] { "User", "Service", "System" })
        {
            var identity = new ClaimsIdentity(BearerTokenDefaults.AuthenticationScheme);
            identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, "caller"));
            identity.AddClaim(new Claim("actor_kind", kind));
            if (kind == "Service") identity.AddClaim(new Claim("credit", "11"));
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity),
                new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(2) },
                BearerTokenDefaults.AuthenticationScheme);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", protector.Protect(ticket));
            Assert.Equal(kind, await client.GetStringAsync("/actor"));
            var result = await client.PostAsJsonAsync("/payments", payment);
            Assert.Equal(kind == "Service" ? HttpStatusCode.OK : HttpStatusCode.Forbidden, result.StatusCode);
        }
        await AssertState(app.Services, 11, 300, 1);
    }
}
