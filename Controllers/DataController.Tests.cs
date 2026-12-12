using System.Linq;
using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Controller;

#pragma warning disable CS1591
public class DataControllerTests
{
    /// <summary>
    /// The removed "proxy" upload inflated anonymous gzip bodies without a limit (about 1 MB could use 4 GB of memory)
    /// </summary>
    [Test]
    public void OnlyExposesPlayerNameRoutes()
    {
        var routes = typeof(DataController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<RouteAttribute>())
            .Select(r => r.Template);

        routes.Should().BeEquivalentTo("playerName", "playerNames");
    }
}
