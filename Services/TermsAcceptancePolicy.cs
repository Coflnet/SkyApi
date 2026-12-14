using System;
using System.Linq;
using Coflnet.Sky.Api.Models;

namespace Coflnet.Sky.Api.Services;

/// <summary>Evaluates current agreement acceptance rules.</summary>
internal sealed record TermsAcceptancePolicy(LegalManifestSnapshot Active = null, LegalManifestSnapshot Pending = null)
{
    private const string VersionsUrl = "https://coflnet.com/legal/versions";

    internal LegalManifestSnapshot ForAcceptance(bool canContinueWithoutAccepting) =>
        canContinueWithoutAccepting ? Active : Pending ?? Active;

    /// <summary>Determines whether the current agreement is effective.</summary>
    private bool IsEffective(DateTime? utcNow = null, bool forceEffective = false) =>
        Active != null
        && (forceEffective || (utcNow ?? DateTime.UtcNow) >= Active.Agreement.EffectiveFromUtc);

    /// <summary>Determines whether current acceptance is required.</summary>
    public bool RequiresCurrentAcceptance(
        bool hasCurrentAgreement,
        DateTime? utcNow = null,
        bool forceEffective = false) =>
        Active == null
        || (IsEffective(utcNow, forceEffective) && !hasCurrentAgreement);

    /// <summary>Determines whether the user may start a new contract.</summary>
    public bool CanStartNewContract(
        bool hasCurrentAgreement,
        DateTime? utcNow = null,
        bool forceEffective = false) =>
        Active != null
        && (!IsEffective(utcNow, forceEffective) || hasCurrentAgreement);

    /// <summary>Gets status.</summary>
    public TermsStatus GetStatus(
        bool hasAcceptedAgreement,
        DateTime? acceptedAtUtc = null,
        DateTime? utcNow = null,
        bool forceEffective = false,
        string locale = "en",
        bool canContinueWithoutAccepting = true,
        LegalManifestSnapshot acceptedManifest = null)
    {
        var manifest = acceptedManifest ?? ForAcceptance(canContinueWithoutAccepting);
        var agreement = manifest?.Agreement;
        var declarationSnapshot = manifest?.PremiumEarlyStart;
        var language = NormalizeLocale(locale);
        var declaration = declarationSnapshot?.Locales.TryGetValue(language, out var text) == true
            ? new LegalDeclaration(declarationSnapshot.Version, language, text)
            : null;
        var documents = agreement?.Documents.Select(document =>
        {
            var localized = document.Locales[language];
            return new LegalAgreementDocument(
                document.Key,
                document.Title,
                document.Version,
                localized.Url,
                localized.Sha256,
                document.AcceptanceHash,
                document.EffectiveFromUtc == agreement.EffectiveFromUtc);
        }).ToArray() ?? [];

        var acceptedActive = hasAcceptedAgreement && Active != null
            && agreement?.Id == Active.Agreement.Id && agreement.Hash == Active.Agreement.Hash;
        var required = !canContinueWithoutAccepting
            || (Active != null
                && RequiresCurrentAcceptance(hasAcceptedAgreement, utcNow, forceEffective));
        return new(
            required,
            canContinueWithoutAccepting,
            !required && CanStartNewContract(acceptedActive, utcNow, forceEffective),
            agreement?.Id ?? "skycofl",
            agreement?.Hash ?? "",
            agreement?.Url ?? VersionsUrl,
            agreement?.Version ?? "",
            agreement?.Hash ?? "",
            hasAcceptedAgreement && agreement != null ? acceptedAtUtc : null,
            VersionsUrl,
            VersionsUrl,
            documents,
            declaration);
    }

    /// <summary>Normalizes locale.</summary>
    public static string NormalizeLocale(string locale) =>
        locale?.StartsWith("de", StringComparison.OrdinalIgnoreCase) == true
            ? "de"
            : "en";

    /// <summary>Normalizes acceptance source.</summary>
    public static string NormalizeAcceptanceSource(string requested, string locale)
    {
        var language = NormalizeLocale(locale);
        var login = $"web-login-{language}";
        return requested == login ? login : $"web-premium-{language}";
    }

}
