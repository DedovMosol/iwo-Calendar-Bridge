using System;
using System.Linq;
using System.Threading.Tasks;
using IwoBridge.App.Configuration;
using IwoBridge.Core.Sync;
using IwoBridge.InMemory;
using IwoBridge.Wpf.Services;
using IwoBridge.Wpf.ViewModels;
using Xunit;

namespace IwoBridge.Wpf.Tests
{
    public sealed class OutlookDestinationTests
    {
        private static readonly DateTime Today = new DateTime(2026, 1, 20);

        [Fact]
        public async Task Outlook_WritesWithoutEws_PreviewIsReadOnly_SecondPreviewIsEmpty()
        {
            (CopyViewModel vm, FakeOutlook outlook, TestSession target) = Setup();
            await vm.RefreshOutlookCommand.ExecuteAsync();
            vm.UseOutlookTarget = true;
            vm.OutlookTarget = outlook.Choices[1];
            vm.UseEws = true; // Нет варианта EWS -> Outlook в этом режиме.

            Assert.True(vm.UseOutlook);
            Assert.False(vm.HasEwsTarget);
            await vm.PreviewCommand.ExecuteAsync();
            Assert.Equal("Создать", Assert.Single(vm.Rows).Kind);
            Assert.Empty(target.Copies.Copies);
            await vm.CopyCommand.ExecuteAsync();
            Assert.True(vm.ResultIsSuccess);
            Assert.Single(target.Copies.Copies);
            await vm.PreviewCommand.ExecuteAsync();
            Assert.True(vm.NothingToDo);
        }

        [Fact]
        public async Task SameCalendarIsRejected_AndChangingDestinationInvalidatesExistingPlan()
        {
            (CopyViewModel vm, FakeOutlook outlook, TestSession target) = Setup();
            await vm.RefreshOutlookCommand.ExecuteAsync();
            vm.UseOutlookTarget = true;
            vm.OutlookTarget = outlook.Choices[0];
            await vm.PreviewCommand.ExecuteAsync();
            Assert.Contains("один и тот же календарь", vm.ValidationError);
            Assert.False(vm.HasPreview);

            vm.OutlookTarget = outlook.Choices[1];
            await vm.PreviewCommand.ExecuteAsync();
            Assert.True(vm.HasPreview);
            vm.Auto.IsEnabled = true;
            vm.UseEwsTarget = true;
            Assert.False(vm.HasPreview);
            Assert.False(vm.Auto.IsEnabled);
            Assert.False(vm.CopyCommand.CanExecute(null));
            Assert.Empty(target.Copies.Copies);
        }

        [Fact]
        public async Task ScheduleUsesSavedFolderKeys_AndNeverSubstitutesAnEwsOrSameNamedCalendar()
        {
            var store = new MemoryCopySettingsStore(new CopySettings(toOutlook: true,
                outlookCalendarKey: "source-id", outlookTargetKey: "target-id", autoCopy: true));
            (CopyViewModel vm, FakeOutlook outlook, TestSession target) = Setup(store);
            var ews = new TestSession(new InMemoryCalendar(Array.Empty<InMemoryEvent>()));
            vm.SetTarget(ews);
            AutoRunOutcome first = await vm.RunScheduledAsync();
            Assert.False(first.IsProblem);
            Assert.Single(target.Copies.Copies);
            Assert.Empty(ews.Copies.Copies);

            SourceChoice previous = outlook.Choices[1];
            outlook.Choices[1] = new SourceChoice(previous.Label, previous.Calendar, key: "other-target-id", openDestination: _ => ews);
            AutoRunOutcome missing = await vm.RunScheduledAsync();
            Assert.True(missing.IsProblem);
            Assert.False(vm.HasTarget);
            Assert.Equal("target-id", store.Current.OutlookTargetKey);
            Assert.Empty(ews.Copies.Copies);
        }

        private static (CopyViewModel Vm, FakeOutlook Outlook, TestSession Target) Setup(ICopySettingsStore? settings = null)
        {
            var target = new TestSession(new InMemoryCalendar(Array.Empty<InMemoryEvent>()));
            DateTime start = DateTime.SpecifyKind(Today.AddHours(8), DateTimeKind.Utc);
            var source = new InMemorySource("Источник", new[] { new SourceItem("id", "Событие", null, "Описание", start, start.AddHours(1)) });
            var outlook = new FakeOutlook(
                new SourceChoice(source.Label, source, isCurrent: true, key: "source-id", openDestination: _ => target),
                new SourceChoice("Другой календарь", new InMemorySource("приёмник", Array.Empty<SourceItem>()),
                    key: "target-id", openDestination: _ => target));
            var vm = new CopyViewModel(new FakeDialogs { AskAnswer = true }, outlook, () => Today, settings);
            return (vm, outlook, target);
        }
    }
}
