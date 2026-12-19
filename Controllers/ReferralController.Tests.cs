using System.Threading.Tasks;
using Coflnet.Sky.Api.Models.Referral;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Controller;

#pragma warning disable CS1591
public class ReferralControllerTests
{
    [TestCase(null)]
    [TestCase("")]
    [TestCase("invalid code")]
    public async Task InvalidCodesAreRejectedBeforeRecordingAReferral(string code)
    {
        var login = new Mock<GoogletokenService>(null, null, null);
        login.Setup(s => s.GetUserWithToken("test", false)).ReturnsAsync(new GoogleUser { Id = 1 });
        var controller = new ReferralController(null, login.Object, null, null, null, new ConfigurationManager(), null)
            { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        controller.Request.Headers.Authorization = "test";

        Assert.That(await controller.TopupOptions(new ReferredBy { RefCode = code }), Is.InstanceOf<BadRequestObjectResult>());
    }
}
#pragma warning restore CS1591
