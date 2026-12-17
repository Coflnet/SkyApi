using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services;

/// <summary>Contains legal manifest service tests.</summary>
[TestFixture]
[NonParallelizable]
public class LegalManifestServiceTests
{
    /// <summary>Performs the future root does not block startup and activates when effective operation.</summary>
    [Test]
    public async Task FutureRootDoesNotBlockStartupAndActivatesWhenEffective()
    {
        var now = DateTimeOffset.Parse("2026-08-07T07:59:00Z");
        var effective = now.AddMinutes(1);
        var delayEntered = NewSignal();
        var resume = NewSignal();
        using var service = CreateService(
            new ManifestHandler(new Fixture("future", effective)),
            () => now,
            (_, token) =>
            {
                delayEntered.TrySetResult();
                return resume.Task.IsCompleted
                    ? Task.Delay(Timeout.InfiniteTimeSpan, token)
                    : resume.Task.WaitAsync(token);
            });

        await service.StartAsync(CancellationToken.None);
        await delayEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.That(service.Agreement, Is.Null);
        var signupStatus = service.Policy.GetStatus(
            false,
            utcNow: now.UtcDateTime,
            canContinueWithoutAccepting: false);
        var existingUserStatus = service.Policy.GetStatus(
            false,
            utcNow: now.UtcDateTime,
            canContinueWithoutAccepting: true);
        var pendingManifest = service.Policy.ForAcceptance(false);
        var acceptedAt = now.UtcDateTime;
        var acceptedSignupStatus = service.Policy.GetStatus(
            true,
            acceptedAt,
            now.UtcDateTime,
            canContinueWithoutAccepting: true,
            acceptedManifest: pendingManifest);
        Assert.Multiple(() =>
        {
            Assert.That(signupStatus.Required, Is.True);
            Assert.That(signupStatus.Hash, Has.Length.EqualTo(64));
            Assert.That(signupStatus.Documents, Has.Count.EqualTo(4));
            Assert.That(signupStatus.CanStartNewContract, Is.False);
            Assert.That(existingUserStatus.Required, Is.False);
            Assert.That(existingUserStatus.Hash, Is.Empty);
            Assert.That(acceptedSignupStatus.Required, Is.False);
            Assert.That(acceptedSignupStatus.Hash, Is.EqualTo(pendingManifest.Agreement.Hash));
            Assert.That(acceptedSignupStatus.AcceptedAtUtc, Is.EqualTo(acceptedAt));
            Assert.That(service.Policy.ForAcceptance(false), Is.Not.Null);
            Assert.That(service.Policy.ForAcceptance(true), Is.Null);
        });

        now = effective;
        resume.TrySetResult();
        await WaitUntil(() => service.Agreement?.Version == "future");
        Assert.Multiple(() =>
        {
            Assert.That(service.Agreement.Id, Is.EqualTo("skycofl"));
            Assert.That(service.Agreement.Documents, Has.Count.EqualTo(4));
            Assert.That(service.Agreement.Hash, Has.Length.EqualTo(64));
            Assert.That(service.Withdrawal?.Version, Is.EqualTo("future"));
            Assert.That(service.PremiumEarlyStart?.Sha256?["en"], Has.Length.EqualTo(64));
            Assert.That(service.Policy.GetStatus(
                false,
                utcNow: now.UtcDateTime,
                canContinueWithoutAccepting: true).Required, Is.True);
            Assert.That(service.Policy.ForAcceptance(true), Is.SameAs(service.Current));
        });
    }

    /// <summary>Performs the unavailable manifest retries and later activates operation.</summary>
    [Test]
    public async Task UnavailableManifestRetriesAndLaterActivates()
    {
        var now = DateTimeOffset.Parse("2026-08-07T08:00:00Z");
        var delayEntered = NewSignal();
        var resume = NewSignal();
        using var service = CreateService(
            new ManifestHandler(new Fixture("retry", now.AddMinutes(-1)), 1),
            () => now,
            (_, token) =>
            {
                delayEntered.TrySetResult();
                return resume.Task.IsCompleted
                    ? Task.Delay(Timeout.InfiniteTimeSpan, token)
                    : resume.Task.WaitAsync(token);
            });

        await service.StartAsync(CancellationToken.None);
        await delayEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.That(service.Agreement, Is.Null);

        resume.TrySetResult();
        await WaitUntil(() => service.Agreement?.Version == "retry");
    }

    /// <summary>Performs the tampered root is not activated operation.</summary>
    [Test]
    public async Task TamperedRootIsNotActivated()
    {
        var now = DateTimeOffset.Parse("2026-08-08T08:00:00Z");
        var retry = NewSignal();
        using var service = CreateService(
            new ManifestHandler(new Fixture("tampered", now, tamperRoot: true)),
            () => now,
            (_, token) =>
            {
                retry.TrySetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, token);
            });

        await service.StartAsync(CancellationToken.None);
        await retry.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.That(service.Agreement, Is.Null);
    }

    /// <summary>Performs the manifest url requires exact coflnet https origin operation.</summary>
    [TestCase("http://coflnet.com/legal/manifest.json")]
    [TestCase("https://legal.coflnet.com/manifest.json")]
    [TestCase("https://coflnet.com:444/manifest.json")]
    public void ManifestUrlRequiresExactCoflnetHttpsOrigin(string url)
    {
        using var service = CreateService(
            new ManifestHandler(new Fixture("origin", DateTimeOffset.UtcNow)),
            () => DateTimeOffset.UtcNow,
            (_, _) => Task.CompletedTask,
            url);

        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await service.StartAsync(CancellationToken.None));
    }

    /// <summary>Drives the refresh loop one delay at a time.</summary>
    internal sealed class LoopDriver : IDisposable
    {
        private readonly SemaphoreSlim entered = new(0);
        private readonly SemaphoreSlim gate = new(0);
        public List<TimeSpan> Delays { get; } = [];

        public Task Delay(TimeSpan duration, CancellationToken token)
        {
            lock (Delays)
                Delays.Add(duration);
            entered.Release();
            return gate.WaitAsync(token);
        }

        /// <summary>Waits until the loop is waiting in a delay, i.e. one iteration finished.</summary>
        public Task Settled() => entered.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5));

        /// <summary>Lets the pending delay elapse and waits for the following iteration.</summary>
        public async Task Tick()
        {
            gate.Release();
            await Settled();
        }

        public void Dispose()
        {
            entered.Dispose();
            gate.Dispose();
        }
    }

    /// <summary>The first load publishes one snapshot and schedules the default refresh.</summary>
    [Test]
    public async Task FirstLoadPublishesSnapshotAndSchedulesRefresh()
    {
        var now = DateTimeOffset.Parse("2026-09-29T08:00:00Z");
        using var driver = new LoopDriver();
        using var service = CreateService(
            new ManifestHandler(new Fixture("v1", now.AddDays(-1))), () => now, driver.Delay);

        await service.StartAsync(CancellationToken.None);
        await driver.Settled();

        Assert.Multiple(() =>
        {
            Assert.That(service.Current.Withdrawal.Version, Is.EqualTo("v1"));
            Assert.That(service.Agreement, Is.SameAs(service.Current.Agreement));
            Assert.That(driver.Delays, Is.EqualTo(new[] { TimeSpan.FromSeconds(300) }));
            Assert.That(service.Policy.Active?.Agreement.Hash, Is.EqualTo(service.Agreement.Hash));
        });
    }

    /// <summary>A manifest changed after the first load is picked up on the next refresh.</summary>
    [Test]
    public async Task ChangedManifestIsPickedUpOnNextRefresh()
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        using var driver = new LoopDriver();
        var handler = new ManifestHandler(new Fixture("v1", now.AddDays(-2)));
        using var service = CreateService(handler, () => now, driver.Delay);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        var first = service.Current;

        handler.Fixture = new Fixture("v2", now.AddDays(-1));
        await driver.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(service.Current, Is.Not.SameAs(first));
            Assert.That(service.Withdrawal.Version, Is.EqualTo("v2"));
            Assert.That(service.Withdrawal.Sha256["en"], Is.Not.EqualTo(first.Withdrawal.Sha256["en"]));
            Assert.That(service.Agreement.Hash, Is.Not.EqualTo(first.Agreement.Hash));
            Assert.That(service.Policy.Active?.Agreement.Hash, Is.EqualTo(service.Agreement.Hash));
        });
    }

    /// <summary>Recomputed hashes do not authorize new wording under a confirmed version.</summary>
    [TestCase("premiumEarlyStart", "declaration_version_reused")]
    [TestCase("terms", "agreement_document_version_reused")]
    [TestCase("withdrawal", "withdrawal_version_reused")]
    public async Task ChangedTextRequiresNewVersion(string changed, string reason)
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        var handler = new ManifestHandler(new Fixture("v1", now));
        var logger = new PublicationLogger();
        using var driver = new LoopDriver();
        using var service = CreateService(handler, () => now, driver.Delay, logger: logger);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        var original = service.Current;
        var rejected = Prometheus.Metrics.CreateCounter("sky_api_legal_manifest_rejected_parts_total", "",
            new Prometheus.CounterConfiguration { LabelNames = ["reason"] }).WithLabels(reason);
        var before = rejected.Value;

        var declarationChanged = changed == "premiumEarlyStart";
        handler.Fixture = new Fixture(declarationChanged ? "v2" : "v1", now,
            declarationVersion: declarationChanged ? "premium-v1" : "premium-v2", changed: changed);
        await driver.Tick();

        Assert.Multiple(() =>
        {
            if (declarationChanged)
                Assert.That(service.PremiumEarlyStart, Is.SameAs(original.PremiumEarlyStart));
            else
                Assert.That(service.PremiumEarlyStart.Version, Is.EqualTo("premium-v2"));
            Assert.That(service.Agreement.Hash, declarationChanged
                ? Is.Not.EqualTo(original.Agreement.Hash) : Is.EqualTo(original.Agreement.Hash));
            if (changed == "withdrawal")
                Assert.That(service.Withdrawal.Sha256, Is.EqualTo(original.Withdrawal.Sha256));
            Assert.That(logger.Errors, Has.Count.EqualTo(1));
            Assert.That(rejected.Value, Is.EqualTo(before + 1));
        });
    }

    /// <summary>Manifest identifiers must stay bounded in publication and repeated rejection logs.</summary>
    [TestCase("premiumEarlyStart")]
    [TestCase("terms")]
    public async Task ManifestLogsBoundKeysAndVersions(string changed)
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        var version = new string('v', 8192);
        var key = new string('k', 8192);
        var handler = new ManifestHandler(new Fixture(version, now, declarationVersion: version, termsKey: key));
        var logger = new PublicationLogger();
        using var driver = new LoopDriver();
        using var service = CreateService(handler, () => now, driver.Delay, logger: logger);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();

        handler.Fixture = new Fixture(version, now, declarationVersion: version, changed: changed, termsKey: key);
        await driver.Tick();
        await driver.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(logger.Errors, Has.Count.EqualTo(2));
            Assert.That(logger.Errors.Select(message => message.Length), Is.All.LessThan(350));
            Assert.That(logger.LastPublication.Length, Is.LessThan(400));
            Assert.That(service.Withdrawal.Version, Is.EqualTo(version));
        });
    }

    /// <summary>Using today's root for a rejected future agreement would publish its declaration early.</summary>
    [Test]
    public async Task ConflictingFutureAgreementDoesNotPublish()
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        var handler = new ManifestHandler(new Fixture("v1", now));
        using var driver = new LoopDriver();
        using var service = CreateService(handler, () => now, driver.Delay);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        var original = service.Current;

        handler.Fixture = new Fixture("v1", now.AddHours(1), declarationVersion: "premium-v2", changed: "terms");
        await driver.Tick();

        Assert.That(service.Current, Is.SameAs(original));
        Assert.That(service.Policy.Pending, Is.Null);
    }

    /// <summary>A rejected replacement cannot attach later wording to an earlier activation.</summary>
    [Test]
    public async Task ConflictingFutureAgreementPreservesPendingSnapshot()
    {
        var now = DateTimeOffset.Parse("2026-09-30T00:00:00Z");
        var handler = new ManifestHandler(new Fixture("v1", now));
        using var driver = new LoopDriver();
        using var service = CreateService(handler, () => now, driver.Delay);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        handler.Fixture = new Fixture("v2", now.AddHours(1), declarationVersion: "d2");
        await driver.Tick();
        var pending = service.Policy.Pending;

        handler.Fixture = new Fixture("v1", now.AddHours(2), declarationVersion: "d3", changed: "terms");
        await driver.Tick();
        now = now.AddHours(1);

        Assert.That(service.PremiumEarlyStart.Version, Is.EqualTo("d2"));
        Assert.That(service.Current, Is.SameAs(pending));
    }

    /// <summary>A rejected effective publication cannot cancel a verified staged agreement.</summary>
    [Test]
    public async Task ConflictingEffectiveAgreementPreservesPendingSnapshot()
    {
        var now = DateTimeOffset.Parse("2026-09-30T00:00:00Z");
        var handler = new ManifestHandler(new Fixture("v1", now));
        using var driver = new LoopDriver();
        using var service = CreateService(handler, () => now, driver.Delay);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        var active = service.Current;
        handler.Fixture = new Fixture("v2", now.AddDays(1), declarationVersion: "d2");
        await driver.Tick();
        var pending = service.Policy.Pending;

        handler.Fixture = new Fixture("v1", now, changed: "terms");
        await driver.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(pending, Is.Not.Null);
            Assert.That(service.Current, Is.SameAs(active));
            Assert.That(service.Policy.Pending, Is.SameAs(pending));
        });
        now = now.AddDays(1);
        Assert.That(service.Current, Is.SameAs(pending));
    }

    /// <summary>A full version history refuses new versions instead of forgetting a verified text.</summary>
    [Test]
    public async Task FullVersionHistoryRefusesNewVersions()
    {
        var now = DateTimeOffset.Parse("2026-09-30T00:00:00Z");
        var handler = new ManifestHandler(new Fixture("v1", now));
        using var driver = new LoopDriver();
        using var service = CreateService(handler, () => now, driver.Delay);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        var original = service.PremiumEarlyStart;
        for (var i = 1; i < LegalManifestService.MaxRememberedVersions; i++)
        {
            handler.Fixture = new Fixture("v1", now, declarationVersion: $"d{i}");
            await driver.Tick();
        }
        var full = service.Current;
        var rejected = Prometheus.Metrics.CreateCounter("sky_api_legal_manifest_rejected_parts_total", "",
            new Prometheus.CounterConfiguration { LabelNames = ["reason"] }).WithLabels("version_history_full");
        var before = rejected.Value;

        handler.Fixture = new Fixture("v1", now, declarationVersion: "overflow");
        await driver.Tick();
        var afterOverflow = service.Current;
        handler.Fixture = new Fixture("v1", now, changed: "premiumEarlyStart");
        await driver.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(full.PremiumEarlyStart.Version, Is.EqualTo($"d{LegalManifestService.MaxRememberedVersions - 1}"));
            Assert.That(afterOverflow, Is.SameAs(full));
            Assert.That(rejected.Value, Is.EqualTo(before + 1));
            Assert.That(service.PremiumEarlyStart.Version, Is.EqualTo(original.Version));
            Assert.That(service.PremiumEarlyStart.Locales, Is.EqualTo(original.Locales));
        });
    }

    /// <summary>Signup can display a staged declaration even if that manifest is later withdrawn.</summary>
    [Test]
    public async Task WithdrawnDeclarationVersionKeepsItsOriginalText()
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        var handler = new ManifestHandler(new Fixture("future", now.AddDays(1)));
        using var driver = new LoopDriver();
        using var service = CreateService(handler, () => now, driver.Delay);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        var shown = service.Policy.ForAcceptance(false).PremiumEarlyStart;
        handler.Fixture = new Fixture("current", now, declarationVersion: "premium-v2");
        await driver.Tick();
        Assert.That(service.Policy.Pending, Is.Null);

        handler.Fixture = new Fixture("current", now, changed: "premiumEarlyStart");
        await driver.Tick();

        Assert.That(service.PremiumEarlyStart.Locales, Is.EqualTo(shown.Locales));
        Assert.That(service.PremiumEarlyStart.Sha256, Is.EqualTo(shown.Sha256));
    }

    /// <summary>An unchanged manifest keeps the same snapshot instance.</summary>
    [Test]
    public async Task UnchangedManifestKeepsSnapshotInstance()
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        using var driver = new LoopDriver();
        using var service = CreateService(
            new ManifestHandler(new Fixture("v1", now.AddDays(-2))), () => now, driver.Delay);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        var first = service.Current;

        await driver.Tick();

        Assert.That(service.Current, Is.SameAs(first));
    }

    /// <summary>A failed refresh keeps the last good snapshot, retries soon and recovers.</summary>
    [Test]
    public async Task FailedRefreshKeepsPreviousSnapshot()
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        using var driver = new LoopDriver();
        var handler = new ManifestHandler(new Fixture("v1", now.AddDays(-2)));
        using var service = CreateService(handler, () => now, driver.Delay);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        var first = service.Current;

        handler.FailAll = true;
        await driver.Tick();
        Assert.Multiple(() =>
        {
            Assert.That(service.Current, Is.SameAs(first));
            Assert.That(service.Policy.Active?.Agreement.Hash, Is.EqualTo(first.Agreement.Hash));
            Assert.That(driver.Delays.Last(), Is.EqualTo(TimeSpan.FromSeconds(30)));
        });

        handler.FailAll = false;
        handler.Fixture = new Fixture("v2", now.AddDays(-1));
        await driver.Tick();
        Assert.That(service.Withdrawal.Version, Is.EqualTo("v2"));
    }

    /// <summary>A reader holding a snapshot taken before a swap never sees mixed values.</summary>
    [Test]
    public async Task SnapshotTakenBeforeSwapStaysConsistent()
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        using var driver = new LoopDriver();
        var handler = new ManifestHandler(new Fixture("v1", now.AddDays(-2)));
        using var service = CreateService(handler, () => now, driver.Delay);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        var reader = service.Current;

        handler.Fixture = new Fixture("v2", now.AddDays(-1));
        await driver.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(reader.Withdrawal.Version, Is.EqualTo("v1"));
            Assert.That(reader.Agreement.Version, Is.EqualTo("v1"));
            Assert.That(reader.Agreement.Documents.All(item => item.Version == "v1"), Is.True);
            Assert.That(service.Current.Withdrawal.Version, Is.EqualTo("v2"));
            Assert.That(service.Current.Agreement.Version, Is.EqualTo("v2"));
        });
    }

    /// <summary>A not yet effective agreement is staged only and the previous snapshot is kept.</summary>
    [Test]
    public async Task FutureAgreementAfterFirstLoadKeepsCurrentSnapshot()
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        using var driver = new LoopDriver();
        var handler = new ManifestHandler(new Fixture("v1", now.AddDays(-2)));
        using var service = CreateService(handler, () => now, driver.Delay);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();

        handler.Fixture = new Fixture("v2", now.AddHours(2));
        await driver.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(service.Withdrawal.Version, Is.EqualTo("v1"));
            Assert.That(service.Policy.ForAcceptance(false).Agreement.Version, Is.EqualTo("v2"));
            Assert.That(driver.Delays.Last(), Is.EqualTo(TimeSpan.FromSeconds(300)));
        });
    }

    /// <summary>Restoring the active manifest cancels the future agreement.</summary>
    [Test]
    public async Task WithdrawnStagedAgreementNeverActivates()
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        var original = new Fixture("v1", now);
        var handler = new ManifestHandler(original);
        using var driver = new LoopDriver();
        using var service = CreateService(handler, () => now, driver.Delay);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        var active = service.Current;

        handler.Fixture = new Fixture("v2", now.AddDays(1));
        await driver.Tick();
        Assert.That(service.Policy.Pending?.Agreement.Version, Is.EqualTo("v2"));
        handler.Fixture = original;
        await driver.Tick();

        Assert.That(service.Policy.Pending, Is.Null);
        now = now.AddDays(1);
        Assert.That(service.Current, Is.SameAs(active));
    }

    /// <summary>A correction may bring the effective date forward.</summary>
    [Test]
    public async Task EarlierReplacementActivatesInsteadOfStagedAgreement()
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        var handler = new ManifestHandler(new Fixture("v1", now));
        using var driver = new LoopDriver();
        using var service = CreateService(handler, () => now, driver.Delay);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();

        handler.Fixture = new Fixture("v2", now.AddDays(2));
        await driver.Tick();
        Assert.That(service.Policy.Pending?.Agreement.Version, Is.EqualTo("v2"));
        handler.Fixture = new Fixture("v3", now.AddDays(1));
        await driver.Tick();

        Assert.That(service.Agreement.Version, Is.EqualTo("v1"));
        now = now.AddDays(1);
        Assert.That(service.Agreement.Version, Is.EqualTo("v3"));
        now = now.AddDays(1);
        Assert.That(service.Agreement.Version, Is.EqualTo("v3"));
    }

    /// <summary>Declaration-only revisions share all publication and effective dates.</summary>
    [Test]
    public async Task LateRefreshCannotRollBackDeclarationWithIdenticalDates()
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        var handler = new ManifestHandler(new Fixture("v1", now));
        var logger = new PublicationLogger();
        using var driver = new LoopDriver();
        using var service = CreateService(handler, () => now, driver.Delay, logger: logger);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        var rejected = Prometheus.Metrics.CreateCounter("sky_api_legal_manifest_rejected_downloads_total", "");
        var before = rejected.Value;

        var resume = NewSignal();
        handler.BeforeManifestResponse = () => resume.Task;
        var delayed = service.RefreshOnceAsync(CancellationToken.None);
        handler.BeforeManifestResponse = null;
        handler.Fixture = new Fixture("v1", now, declarationVersion: "premium-v2");
        await driver.Tick();
        Assert.That(service.PremiumEarlyStart.Version, Is.EqualTo("premium-v2"));
        resume.SetResult();
        await delayed;

        Assert.That(service.PremiumEarlyStart.Version, Is.EqualTo("premium-v2"));
        Assert.That(rejected.Value, Is.EqualTo(before + 1));
        Assert.That(logger.WarningCount, Is.EqualTo(1));
    }

    /// <summary>A download of the old agreement can finish after a reader activates the staged one.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task LateRefreshCannotUndoVerifiedActivation(bool samePublicationTime)
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        var effective = now.AddMinutes(1);
        var original = new Fixture("v1", now.AddDays(-1), withdrawalDate: samePublicationTime ? effective : null);
        var handler = new ManifestHandler(original);
        using var driver = new LoopDriver();
        using var service = CreateService(handler, () => now, driver.Delay);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        handler.Fixture = new Fixture("v2", effective, declarationVersion: "premium-v2");
        await driver.Tick();
        var staged = service.Policy.Pending;
        Assert.That(staged?.Agreement.Version, Is.EqualTo("v2"));

        var entered = NewSignal();
        var resume = NewSignal();
        handler.Fixture = original;
        handler.BeforeManifestResponse = () =>
        {
            entered.SetResult();
            return resume.Task;
        };
        var refresh = driver.Tick();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        now = effective;
        var activated = service.Current;
        resume.SetResult();
        await refresh;

        Assert.That(activated, Is.SameAs(staged));
        Assert.That(service.Current, Is.SameAs(staged));
        Assert.That(driver.Delays.Last(), Is.EqualTo(TimeSpan.Zero));

        handler.BeforeManifestResponse = null;
        handler.Fixture = new Fixture("v3", now);
        await driver.Tick();
        Assert.That(service.Agreement.Version, Is.EqualTo("v3"));
        Assert.That(driver.Delays.Last(), Is.EqualTo(TimeSpan.FromSeconds(300)));
    }

    /// <summary>A newer publication may deliberately select the original agreement again.</summary>
    [Test]
    public async Task NewerManifestCanRestoreAnEarlierAgreement()
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        var originalDate = now.AddDays(-2);
        var handler = new ManifestHandler(new Fixture("v1", originalDate));
        using var driver = new LoopDriver();
        using var service = CreateService(handler, () => now, driver.Delay);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        var originalHash = service.Agreement.Hash;
        handler.Fixture = new Fixture("v2", now.AddDays(-1));
        await driver.Tick();
        Assert.That(service.Agreement.Hash, Is.Not.EqualTo(originalHash));

        handler.Fixture = new Fixture("v1", originalDate);
        await driver.Tick();
        Assert.That(service.Agreement.Hash, Is.EqualTo(originalHash));
    }

    /// <summary>A reader can see the complete transition even while the logger is stalled.</summary>
    [Test]
    public async Task PolicyAndManifestChangeTogetherWhileLoggingIsBlocked()
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        using var driver = new LoopDriver();
        var handler = new ManifestHandler(new Fixture("v1", now.AddDays(-2)));
        var logger = new PublicationLogger();
        using var service = CreateService(handler, () => now, driver.Delay, logger: logger);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();

        var logging = NewSignal();
        using var resume = new ManualResetEventSlim();
        logger.OnPublish = () =>
        {
            logging.SetResult();
            resume.Wait(TimeSpan.FromSeconds(5));
        };
        handler.Fixture = new Fixture("v2", now.AddDays(-1), declarationVersion: "premium-v2");
        var refresh = driver.Tick();
        await logging.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            var reader = Task.Run(() => (service.Agreement, service.Policy.GetStatus(false)));
            var (agreement, status) = await reader.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.That((agreement.Version, status.Hash, status.PremiumPurchaseDeclaration.Version),
                Is.EqualTo(("v2", agreement.Hash, "premium-v2")));
        }
        finally
        {
            resume.Set();
            await refresh;
        }
    }

    private sealed class PublicationLogger : ILogger<LegalManifestService>
    {
        public Action OnPublish { get; set; }
        public int WarningCount { get; private set; }
        public List<string> Errors { get; } = [];
        public string LastPublication { get; private set; }
        public IDisposable BeginScope<TState>(TState state) => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception error,
            Func<TState, Exception, string> formatter)
        {
            if (level == LogLevel.Information)
            {
                LastPublication = formatter(state, error);
                OnPublish?.Invoke();
            }
            if (level == LogLevel.Warning)
                WarningCount++;
            if (level == LogLevel.Error)
                Errors.Add(formatter(state, error));
        }
    }

    /// <summary>Activation cannot depend on a successful download or the next retry.</summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task VerifiedPendingManifestActivatesDuringOutage(bool warm)
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        var effective = now.AddMinutes(6);
        using var driver = new LoopDriver();
        var staged = new Fixture("v2", effective, declarationVersion: "premium-v2");
        var handler = new ManifestHandler(warm ? new Fixture("v1", now) : staged);
        using var service = CreateService(handler, () => now, driver.Delay);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        if (warm)
        {
            handler.Fixture = staged;
            await driver.Tick();
        }
        var pending = service.Policy.ForAcceptance(false);
        handler.FailAll = true;
        now = effective.AddSeconds(-5);
        await driver.Tick();
        Assert.That(service.Agreement?.Version, Is.EqualTo(warm ? "v1" : null));
        Assert.That(driver.Delays.Last(), Is.EqualTo(TimeSpan.FromSeconds(5)));

        now = effective;
        Assert.Multiple(() =>
        {
            Assert.That(service.Current, Is.SameAs(pending));
            Assert.That(service.Withdrawal?.Version, Is.EqualTo("v2"));
            Assert.That(service.PremiumEarlyStart?.Version, Is.EqualTo("premium-v2"));
            Assert.That(service.Policy.Active?.Agreement.Hash, Is.EqualTo(pending.Agreement.Hash));
        });
        await driver.Tick();
        Assert.That(service.Current, Is.SameAs(pending));
    }

    /// <summary>Accepting a future signup agreement does not satisfy today's purchase requirement.</summary>
    [Test]
    public async Task StagedSignupAcceptanceDoesNotAuthorizeActiveContract()
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        using var driver = new LoopDriver();
        var handler = new ManifestHandler(new Fixture("v1", now.AddDays(-1)));
        using var service = CreateService(handler, () => now, driver.Delay);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        handler.Fixture = new Fixture("v2", now.AddHours(1), declarationVersion: "premium-v2");
        await driver.Tick();

        var pending = service.Policy.ForAcceptance(false);
        var status = service.Policy.GetStatus(true, now.UtcDateTime, now.UtcDateTime,
            acceptedManifest: pending);

        Assert.Multiple(() =>
        {
            Assert.That(status.Hash, Is.EqualTo(pending.Agreement.Hash));
            Assert.That(status.AcceptedAtUtc, Is.EqualTo(now.UtcDateTime));
            Assert.That(status.PremiumPurchaseDeclaration.Version, Is.EqualTo("premium-v2"));
            Assert.That(status.CanStartNewContract, Is.False);
            Assert.That(service.Policy.GetStatus(true, utcNow: now.UtcDateTime).CanStartNewContract, Is.True);
        });
    }

    /// <summary>Staging counts as verification, activation and failed loads do not.</summary>
    [Test]
    public async Task StagingUpdatesLastSuccessfulVerification()
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        using var driver = new LoopDriver();
        var handler = new ManifestHandler(new Fixture("v1", now));
        using var service = CreateService(handler, () => now, driver.Delay);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        now = now.AddMinutes(5);
        var verifiedAt = now.ToUnixTimeSeconds();
        handler.Fixture = new Fixture("v2", now.AddMinutes(1));
        await driver.Tick();
        var gauge = Prometheus.Metrics.CreateGauge("sky_api_legal_manifest_loaded_timestamp_seconds", "");
        Assert.That(gauge.Value, Is.EqualTo(verifiedAt));

        now = now.AddMinutes(1);
        handler.FailAll = true;
        await driver.Tick();
        Assert.That(gauge.Value, Is.EqualTo(verifiedAt));
    }

    /// <summary>The refresh interval is read from configuration and clamped to 30..3600 seconds.</summary>
    [TestCase(null, 300)]
    [TestCase("", 300)]
    [TestCase("abc", 300)]
    [TestCase("120", 120)]
    [TestCase("1", 30)]
    [TestCase("-5", 30)]
    [TestCase("86400", 3600)]
    public void RefreshIntervalIsClamped(string configured, int expectedSeconds)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string> { ["LEGAL_MANIFEST_REFRESH_SECONDS"] = configured }).Build();

        Assert.That(
            LegalManifestService.ResolveRefreshInterval(configuration),
            Is.EqualTo(TimeSpan.FromSeconds(expectedSeconds)));
    }

    /// <summary>A cold pod can pick up a correction before the staged agreement takes effect.</summary>
    [Test]
    public async Task ColdStagedAgreementRefreshesAtConfiguredInterval()
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        var handler = new ManifestHandler(new Fixture("future", now.AddHours(2)));
        using var driver = new LoopDriver();
        using var service = CreateService(handler, () => now, driver.Delay, refreshSeconds: "30");
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        Assert.That(service.Current, Is.Null);
        Assert.That(driver.Delays.Single(), Is.EqualTo(TimeSpan.FromSeconds(30)));

        handler.Fixture = new Fixture("current", now);
        now = now.AddSeconds(30);
        await driver.Tick();
        Assert.That(service.Agreement.Version, Is.EqualTo("current"));
    }

    /// <summary>The configured refresh interval drives the loop delay.</summary>
    [Test]
    public async Task ConfiguredRefreshIntervalIsUsed()
    {
        var now = DateTimeOffset.Parse("2026-09-30T08:00:00Z");
        using var driver = new LoopDriver();
        using var service = CreateService(
            new ManifestHandler(new Fixture("v1", now.AddDays(-2))),
            () => now,
            driver.Delay,
            refreshSeconds: "45");
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();

        Assert.That(driver.Delays.Single(), Is.EqualTo(TimeSpan.FromSeconds(45)));
    }

    internal static LegalManifestService CreateService(
        HttpMessageHandler handler,
        Func<DateTimeOffset> utcNow,
        Func<TimeSpan, CancellationToken, Task> delay,
        string url = "https://coflnet.com/legal/manifest.json",
        string refreshSeconds = null,
        ILogger<LegalManifestService> logger = null,
        Func<int, string, string, Task<AgreementAcceptanceRecord>> lookupAcceptance = null) =>
        new(
            new ClientFactory(new HttpClient(handler)),
            new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string>
                {
                    ["LEGAL_MANIFEST_URL"] = url,
                    ["LEGAL_MANIFEST_REFRESH_SECONDS"] = refreshSeconds
                }).Build(),
            logger ?? NullLogger<LegalManifestService>.Instance,
            utcNow,
            delay,
            lookupAcceptance);

    private static string Hash(byte[] value) =>
        Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    internal sealed class Fixture
    {
        private readonly Dictionary<string, byte[]> routes = [];
        public byte[] Manifest { get; }

        public Fixture(string version, DateTimeOffset effective, bool tamperRoot = false,
            string declarationVersion = "premium-v1", DateTimeOffset? withdrawalDate = null, string changed = null,
            string termsKey = "terms")
        {
            var documents = new[]
            {
                new DocumentFixture(termsKey, "Core Terms", version, effective, changed == "terms"),
                new DocumentFixture("commerceTerms", "Commerce Terms", version, effective),
                new DocumentFixture("aiTerms", "AI Terms", version, effective),
                new DocumentFixture("skycoflTerms", "SkyCofl Terms", version, effective)
            };
            foreach (var document in documents)
            {
                routes[$"/{document.Key}-en"] = document.English;
                routes[$"/{document.Key}-de"] = document.German;
            }

            var core = Node("core", "shared", [documents[0]], []);
            var commerce = Node("commerce", "shared", [documents[1]], [Dependency("core", core)]);
            var ai = Node("ai", "shared", [documents[2]], [Dependency("core", core)]);
            var root = Node("skycofl", "service", [documents[3]],
                [Dependency("ai", ai), Dependency("commerce", commerce)]);
            foreach (var node in new[] { core, commerce, ai, root })
                routes[$"/legal/agreements/{node.Hash}.json"] = node.Bytes;
            if (tamperRoot)
                routes[$"/legal/agreements/{root.Hash}.json"] = Encoding.UTF8.GetBytes("{}");

            var withdrawal = new DocumentFixture("withdrawal", "Withdrawal", version, withdrawalDate ?? effective,
                changed == "withdrawal");
            routes["/withdrawal-en"] = withdrawal.English;
            routes["/withdrawal-de"] = withdrawal.German;
            var premiumEn = $"I want Premium to start now. ({declarationVersion})";
            if (changed == "premiumEarlyStart")
                premiumEn += " Revised.";
            var premiumDe = $"Premium soll jetzt beginnen. ({declarationVersion})";
            Manifest = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 1,
                source = "https://coflnet.com",
                agreementTreeVersion = 1,
                documents = documents.ToDictionary(item => item.Key, item => item.Json)
                    .Append(new("withdrawal", withdrawal.Json))
                    .ToDictionary(item => item.Key, item => item.Value),
                agreements = new Dictionary<string, object>
                {
                    ["skycofl"] = new
                    {
                        type = "service",
                        agreementHash = root.Hash,
                        agreementUrl = $"https://coflnet.com/legal/agreements/{root.Hash}.json",
                        resolvedDocuments = documents.Select(item => item.Summary)
                    }
                },
                declarations = new Dictionary<string, object>
                {
                    ["premiumEarlyStart"] = new
                    {
                        version = declarationVersion,
                        locales = new Dictionary<string, object>
                        {
                            ["en"] = new { text = premiumEn, sha256 = Hash(Encoding.UTF8.GetBytes(premiumEn)) },
                            ["de"] = new { text = premiumDe, sha256 = Hash(Encoding.UTF8.GetBytes(premiumDe)) }
                        }
                    }
                }
            });
        }

        public byte[] Get(string path) => routes.GetValueOrDefault(path);

        private static NodeFixture Node(
            string id,
            string type,
            IEnumerable<DocumentFixture> documents,
            IEnumerable<object> dependencies)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 1,
                kind = "coflnet-legal-agreement-node",
                id,
                type,
                documents = documents.Select(item => item.Json),
                dependencies
            });
            return new(bytes, Hash(bytes));
        }

        private static object Dependency(string id, NodeFixture node) => new
        {
            id,
            agreementHash = node.Hash,
            path = $"/legal/agreements/{node.Hash}.json"
        };
    }

    private sealed class DocumentFixture
    {
        public string Key { get; }
        public byte[] English { get; }
        public byte[] German { get; }
        public object Json { get; }
        public object Summary { get; }

        public DocumentFixture(string key, string title, string version, DateTimeOffset effective, bool changed = false)
        {
            Key = key;
            English = Encoding.UTF8.GetBytes($"{key} English {version}");
            German = Encoding.UTF8.GetBytes($"{key} German {version}" + (changed ? " Revised." : ""));
            var englishHash = Hash(English);
            var germanHash = Hash(German);
            var acceptanceHash = Hash(Encoding.UTF8.GetBytes(
                $"version={version}\nen={englishHash}\nde={germanHash}\n"));
            Json = new
            {
                key,
                title,
                version,
                publishedAtUtc = effective.ToString("O"),
                effectiveFromUtc = effective.ToString("O"),
                acceptanceHash,
                locales = new Dictionary<string, object>
                {
                    ["en"] = new { url = $"https://coflnet.com/{key}-en", sha256 = englishHash },
                    ["de"] = new { url = $"https://coflnet.com/{key}-de", sha256 = germanHash }
                }
            };
            Summary = new { key, version, acceptanceHash };
        }
    }

    private sealed record NodeFixture(byte[] Bytes, string Hash);

    private sealed class ClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    internal sealed class ManifestHandler(Fixture fixture, int failures = 0) : HttpMessageHandler
    {
        private int manifestRequests;
        public Fixture Fixture { get; set; } = fixture;
        public bool FailAll { get; set; }
        public Func<Task> BeforeManifestResponse { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (FailAll)
                throw new HttpRequestException("manifest host down");
            if (path == "/legal/manifest.json"
                && Interlocked.Increment(ref manifestRequests) <= failures)
                throw new HttpRequestException("temporarily unavailable");
            var content = path == "/legal/manifest.json" ? Fixture.Manifest : Fixture.Get(path);
            if (path == "/legal/manifest.json" && BeforeManifestResponse != null)
                await BeforeManifestResponse().WaitAsync(cancellationToken);
            return new HttpResponseMessage(
                content == null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            {
                Content = content == null ? null : new ByteArrayContent(content)
            };
        }
    }
}
