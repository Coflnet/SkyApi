using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Coflnet.Sky.Api;

#pragma warning disable CS1591
public class GoogletokenServiceTests
{
    private readonly InMemoryTokenService sessions = new(
        InMemoryTokenService.User(1), InMemoryTokenService.User(2), InMemoryTokenService.User(3, "single@example.com"));

    [TestCase("")]
    [TestCase("Bearer ")]
    public async Task SessionOpensTheAccountItWasIssuedForWhenTheEmailIsShared(string prefix)
    {
        var token = sessions.CreateToken(2, InMemoryTokenService.SharedEmail);

        Assert.That((await Service().GetUserWithToken(prefix + token)).Id, Is.EqualTo(2));
    }

    [Test]
    public async Task OldSessionOnlyWorksForAUniqueEmail()
    {
        Assert.That((await Service().GetUserWithToken(InMemoryTokenService.OldToken("single@example.com"))).Id, Is.EqualTo(3));
        AssertRefused(InMemoryTokenService.OldToken());
    }

    [Test]
    public void MalformedIdIsRefused()
    {
        AssertRefused(InMemoryTokenService.TokenWithIds("abc"));
    }

    [Test]
    public void SessionOfADeletedAccountIsRefused()
    {
        AssertRefused(sessions.CreateToken(99, "gone@example.com"), "no longer exists");
        AssertRefused(InMemoryTokenService.OldToken("gone@example.com"), "no longer exists");
    }

    private GoogletokenService Service() => new(sessions, NullLogger<GoogletokenService>.Instance, null);

    private void AssertRefused(string token, string reason = "clearly belong to one account")
    {
        var error = Assert.ThrowsAsync<CoflnetException>(() => Service().GetUserWithToken(token));
        Assert.That(error.Slug, Is.EqualTo("invalid_token"));
        Assert.That(error.Message, Does.Contain(reason));
    }
}
