using System.Collections.Generic;
using System.Linq;
using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Core;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services.Description.Tests;

#pragma warning disable CS1591
public class DarkAuctionPetAdjustTests
{
    [TestCase(0)]
    [TestCase(5)]
    public void MissingPetIsIgnored(int slots)
    {
        var auctions = Enumerable.Repeat<(SaveAuction auction, string[] desc)>(default, slots).ToList();

        Assert.DoesNotThrow(() => new DarkAuctionPetAdjust().Modify(PetRound(auctions)));
    }

    [Test]
    public void PetExperienceIsReset()
    {
        var pet = new SaveAuction { FlatenedNBT = new() { ["exp"] = "123" } };
        var auctions = Enumerable.Repeat<(SaveAuction auction, string[] desc)>(default, 4).ToList();
        auctions.Add((pet, []));

        new DarkAuctionPetAdjust().Modify(PetRound(auctions));

        Assert.That(pet.FlatenedNBT["exp"], Is.EqualTo("0"));
    }

    private static ModDescriptionService.PreRequestContainer PetRound(List<(SaveAuction auction, string[] desc)> auctions) => new()
    {
        inventory = new InventoryDataWithSettings { ChestName = "Pet - Round 1" },
        auctionRepresent = auctions
    };
}
