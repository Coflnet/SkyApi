#nullable enable
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services;

public class MinionSetupValidatorTests
{
    private static MinionSetupInput Setup(string id = "a", string tag = "COAL_GENERATOR_5")
        => new() { Id = id, GeneratorTag = tag };

    private static string? Validate(params MinionSetupInput[] setups)
        => MinionSetupValidator.Validate(new MinionSetupRequest { Setups = setups.ToList() });

    [Test]
    public void AValidRequest_HasNoProblem()
    {
        var setup = Setup();
        setup.Fuel = "ENCHANTED_LAVA_BUCKET";
        setup.Upgrades = ["COMPACTOR", "MINION_EXPANDER"];

        Validate(setup).Should().BeNull();
    }

    [Test]
    public void NullOrEmpty_IsRejected()
    {
        MinionSetupValidator.Validate(null).Should().NotBeNull();
        Validate().Should().Contain("at least one");
    }

    [Test]
    public void MoreThanTheCap_IsRejected()
    {
        var setups = Enumerable.Range(0, MinionSetupValidator.MaxSetups + 1).Select(i => Setup("s" + i)).ToArray();

        Validate(setups).Should().Contain("at most 64");
        Validate(setups.Take(MinionSetupValidator.MaxSetups).ToArray()).Should().BeNull();
    }

    [Test]
    public void DuplicateIds_AreRejected()
    {
        Validate(Setup("a"), Setup("a")).Should().Contain("duplicate id");
    }

    [TestCase("")]
    [TestCase("COAL")]
    [TestCase("COAL_GENERATOR_x")]
    [TestCase("../etc/passwd")]
    [TestCase("COAL_GENERATOR_99999999999")]
    public void ABadGeneratorTag_IsRejected(string tag)
    {
        Validate(Setup("a", tag)).Should().Contain("generatorTag");
    }

    [Test]
    public void AnOverlongTag_IsRejectedBeforeAnyMatching()
    {
        Validate(Setup("a", new string('A', 100000) + "_GENERATOR_5")).Should().Contain("generatorTag");
    }

    [TestCase(0)]
    [TestCase(13)]
    public void ATierOutOfRange_IsRejected(int tier)
    {
        var setup = Setup("a", "COAL_GENERATOR");
        setup.Tier = tier;

        Validate(setup).Should().Contain("tier must be between");
    }

    [Test]
    public void ATagWithoutSuffix_NeedsTheTierField()
    {
        Validate(Setup("a", "COAL_GENERATOR")).Should().Contain("tier is required");
    }

    [Test]
    public void ABadItemTag_IsRejected()
    {
        var setup = Setup();
        setup.Upgrades = ["COMPACTOR; DROP"];

        Validate(setup).Should().Contain("invalid item tag");
    }

    [Test]
    public void TooManyUpgrades_AreRejected()
    {
        var setup = Setup();
        setup.Upgrades = Enumerable.Repeat("COMPACTOR", MinionSetupValidator.MaxUpgrades + 1).ToList();

        Validate(setup).Should().Contain("upgrades");
    }

    [TestCase(0.0)]
    [TestCase(1000.0)]
    [TestCase(double.NaN)]
    public void AwayHoursOutOfRange_AreRejected(double hours)
    {
        var request = new MinionSetupRequest { Setups = [Setup()], AwayHours = hours };

        MinionSetupValidator.Validate(request).Should().Contain("awayHours");
    }

    [TestCase("LILY_PAD_GENERATOR_7", "Lily Pad Minion", 7)]
    [TestCase("COAL_GENERATOR_1", "Coal Minion", 1)]
    [TestCase("CAVESPIDER_GENERATOR_3", "Cave Spider Minion", 3)]
    [TestCase("ENDER_STONE_GENERATOR", "End Stone Minion", null)]
    public void GeneratorTags_MapToTheNamesOfTheData(string tag, string name, int? tier)
    {
        MinionTagNames.TryParse(tag, out var type, out var parsedTier).Should().BeTrue();

        MinionTagNames.DataName(type).Should().Be(name);
        parsedTier.Should().Be(tier);
    }
}
