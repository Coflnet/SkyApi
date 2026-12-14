using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using Coflnet.Sky.Api.Models;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services;

/// <summary>Contains terms acceptance policy tests.</summary>
public class TermsAcceptancePolicyTests
{
    private static readonly DateTime EffectiveAtUtc =
        new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly TermsAcceptancePolicy policy = new(new(Agreement(), null, new(
        "premium-start-v1",
        new Dictionary<string, string>
        {
            ["en"] = "English declaration",
            ["de"] = "Deutsche Erklärung"
        })));

    /// <summary>Performs the status exposes root and complete localized bundle operation.</summary>
    [Test]
    public void Status_exposes_root_and_complete_localized_bundle()
    {
        var acceptedAt = EffectiveAtUtc.AddMinutes(1);

        var status = policy.GetStatus(
            true,
            acceptedAt,
            EffectiveAtUtc,
            locale: "de-DE");

        Assert.Multiple(() =>
        {
            Assert.That(status.Required, Is.False);
            Assert.That(status.CanContinueWithoutAccepting, Is.True);
            Assert.That(status.CanStartNewContract, Is.True);
            Assert.That(status.AgreementId, Is.EqualTo("skycofl"));
            Assert.That(status.AgreementHash, Is.EqualTo(new string('a', 64)));
            Assert.That(status.AgreementUrl, Does.EndWith("root.json"));
            Assert.That(status.EnglishUrl,
                Is.EqualTo("https://coflnet.com/legal/versions"));
            Assert.That(status.GermanUrl, Is.EqualTo(status.EnglishUrl));
            Assert.That(status.AcceptedAtUtc, Is.EqualTo(acceptedAt));
            Assert.That(status.Documents.Select(item => item.Key), Is.EqualTo(
                new[] { "terms", "commerceTerms", "aiTerms", "skycoflTerms" }));
            Assert.That(status.Documents, Has.All.Property("Url").Contains("-de"));
            Assert.That(status.Documents.Single(item => item.Key == "commerceTerms").Changed, Is.True);
            Assert.That(status.Documents.Where(item => item.Key != "commerceTerms"),
                Has.All.Property("Changed").False);
            Assert.That(status.PremiumPurchaseDeclaration.Locale, Is.EqualTo("de"));
        });
    }

    /// <summary>Performs the signup without prior terms cannot continue without accepting operation.</summary>
    [Test]
    public void Signup_without_prior_terms_cannot_continue_without_accepting()
    {
        var status = policy.GetStatus(
            false,
            utcNow: EffectiveAtUtc,
            canContinueWithoutAccepting: false);

        Assert.Multiple(() =>
        {
            Assert.That(status.Required, Is.True);
            Assert.That(status.CanContinueWithoutAccepting, Is.False);
            Assert.That(status.CanStartNewContract, Is.False);
        });
    }

    /// <summary>Users under prior terms are prompted once the current root is effective.</summary>
    [Test]
    public void Prior_terms_require_review_once_current_root_is_effective()
    {
        var status = policy.GetStatus(
            false,
            utcNow: EffectiveAtUtc,
            canContinueWithoutAccepting: true);

        Assert.Multiple(() =>
        {
            Assert.That(status.Required, Is.True);
            Assert.That(status.CanContinueWithoutAccepting, Is.True);
            Assert.That(status.CanStartNewContract, Is.False);
        });
    }

    /// <summary>Performs the current root hash controls contract eligibility operation.</summary>
    [Test]
    public void Current_root_hash_controls_contract_eligibility()
    {
        Assert.That(policy.CanStartNewContract(true, EffectiveAtUtc), Is.True);
        Assert.That(policy.CanStartNewContract(false, EffectiveAtUtc), Is.False);
        Assert.That(policy.RequiresCurrentAcceptance(false, EffectiveAtUtc), Is.True);
    }

    /// <summary>Performs the agreement is not required before effective time operation.</summary>
    [Test]
    public void Agreement_is_not_required_before_effective_time()
    {
        var before = EffectiveAtUtc.AddTicks(-1);

        Assert.That(policy.RequiresCurrentAcceptance(false, before), Is.False);
        Assert.That(policy.CanStartNewContract(false, before), Is.True);
    }

    /// <summary>Performs the missing verified root fails closed for new contracts operation.</summary>
    [Test]
    public void Missing_verified_root_fails_closed_for_new_contracts()
    {
        var policy = new TermsAcceptancePolicy();

        Assert.That(policy.RequiresCurrentAcceptance(false), Is.True);
        Assert.That(policy.CanStartNewContract(false), Is.False);
    }

    /// <summary>Users covered by a prior agreement can continue while the current root is unavailable.</summary>
    [Test]
    public void Missing_verified_root_does_not_block_users_under_prior_terms()
    {
        var policy = new TermsAcceptancePolicy();

        var status = policy.GetStatus(
            false,
            canContinueWithoutAccepting: true);

        Assert.Multiple(() =>
        {
            Assert.That(status.Required, Is.False);
            Assert.That(status.CanContinueWithoutAccepting, Is.True);
            Assert.That(status.CanStartNewContract, Is.False);
        });
    }

    /// <summary>Accepts ance validation is attached to the record parameter.</summary>
    [Test]
    public void Acceptance_validation_is_attached_to_the_record_parameter()
    {
        var constructor = typeof(AcceptTermsRequest).GetConstructors().Single();
        var parameter = constructor.GetParameters()
            .Single(item => item.Name == nameof(AcceptTermsRequest.Hash));
        var property = typeof(AcceptTermsRequest)
            .GetProperty(nameof(AcceptTermsRequest.Hash));

        Assert.Multiple(() =>
        {
            Assert.That(parameter.GetCustomAttributes(typeof(RequiredAttribute), false),
                Has.Length.EqualTo(1));
            Assert.That(property!.GetCustomAttributes(typeof(RequiredAttribute), false),
                Is.Empty);
        });
    }

    /// <summary>Accepts ance source is limited to the authenticated web surface.</summary>
    [TestCase("web-login-de", "de-DE", "web-login-de")]
    [TestCase("web-login-en", "en-US", "web-login-en")]
    [TestCase("web-login-de", "en-US", "web-premium-en")]
    [TestCase("anything", "de-DE", "web-premium-de")]
    public void Acceptance_source_is_limited_to_the_authenticated_web_surface(
        string requested,
        string locale,
        string expected) =>
        Assert.That(
            TermsAcceptancePolicy.NormalizeAcceptanceSource(requested, locale),
            Is.EqualTo(expected));

    private static LegalAgreementSnapshot Agreement()
    {
        var keys = new[] { "terms", "commerceTerms", "aiTerms", "skycoflTerms" };
        return new(
            "skycofl",
            "2030-01-01",
            new string('a', 64),
            "https://coflnet.com/legal/agreements/root.json",
            EffectiveAtUtc,
            EffectiveAtUtc,
            keys.Select(key => new LegalAgreementDocumentSnapshot(
                key,
                $"{key} title",
                key == "commerceTerms" ? "2030-01-01" : "2029-01-01",
                new string('b', 64),
                key == "commerceTerms" ? EffectiveAtUtc : EffectiveAtUtc.AddYears(-1),
                key == "commerceTerms" ? EffectiveAtUtc : EffectiveAtUtc.AddYears(-1),
                new Dictionary<string, LegalLocaleSnapshot>
                {
                    ["en"] = new($"https://coflnet.com/{key}-en", new string('c', 64)),
                    ["de"] = new($"https://coflnet.com/{key}-de", new string('d', 64))
                })).ToArray());
    }
}
