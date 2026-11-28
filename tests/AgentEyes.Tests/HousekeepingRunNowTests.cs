using System;
using System.Threading.Tasks;
using AgentEyes;
using AgentEyes.Housekeeping;
using Xunit;

namespace AgentEyes.Tests
{
    /// <summary>
    /// Issue #235: the Storage tab's Preview and Clean up now go through
    /// <see cref="RepairService.RunHousekeepingNowAsync"/> with the settings on screen. These pin that
    /// the override is what the pass runs with, and that the report names the real trigger - the step
    /// seam used to label every on-demand pass "repair-pass", so GET /housekeeping could not say which
    /// pass its lastReport described (found by the #235 proof harness).
    ///
    /// The step is replaced by an observer, so no file is read and nothing is deleted.
    /// </summary>
    [Collection(PostRecordingCollection.Name)]
    public sealed class HousekeepingRunNowTests : IDisposable
    {
        public void Dispose() => RepairService.RestoreDefaultSteps();

        [Fact]
        public async Task RunHousekeepingNowAsync_WithOverride_RunsWithItAndReportsTheRealTrigger()
        {
            HousekeepingSettings? seen = null;
            RepairService.HousekeepStep = (root, settings, shouldYield) =>
            {
                seen = settings;
                return new HousekeepingReport { Trigger = "repair-pass", ReportOnly = settings.ReportOnly };
            };
            var repair = new RepairService(() => false)
            {
                HousekeepingSettings = () => new HousekeepingSettings { KeepVideoDays = 99 },
            };
            var overrideSettings = new HousekeepingSettings { ReportOnly = true, KeepVideoDays = 10, DeleteRecordingDays = 400 };

            var report = await repair.RunHousekeepingNowAsync("settings-preview", overrideSettings);

            Assert.Same(overrideSettings, seen);
            Assert.Equal("settings-preview", report.Trigger);
            Assert.True(report.ReportOnly);
            Assert.Same(report, repair.LastHousekeepingReport);
        }

        [Fact]
        public async Task RunHousekeepingNowAsync_NoOverride_UsesTheConfiguredSettings()
        {
            HousekeepingSettings? seen = null;
            RepairService.HousekeepStep = (root, settings, shouldYield) =>
            {
                seen = settings;
                return new HousekeepingReport();
            };
            var configured = new HousekeepingSettings { KeepVideoDays = 12 };
            var repair = new RepairService(() => false) { HousekeepingSettings = () => configured };

            var report = await repair.RunHousekeepingNowAsync("api");

            Assert.Same(configured, seen);
            Assert.Equal("api", report.Trigger);
        }

        [Fact]
        public async Task RunHousekeepingNowAsync_WhileRecording_IsRefusedWithAReason()
        {
            bool ran = false;
            RepairService.HousekeepStep = (root, settings, shouldYield) => { ran = true; return new HousekeepingReport(); };
            var repair = new RepairService(() => true);

            var report = await repair.RunHousekeepingNowAsync("settings-cleanup", new HousekeepingSettings());

            Assert.False(ran);
            Assert.Contains("recording is in progress", report.NotRun);
        }
    }
}
