using System.Reflection;

using Dalamud.Game.Tooltip;
using Dalamud.Game.Tooltip.Classes;
using Dalamud.Interface.Internal.Windows.SelfTest;
using Dalamud.Interface.Internal.Windows.SelfTest.Steps;
using Dalamud.Plugin.SelfTest;
using Dalamud.Plugin.SelfTest.Internal;
using Dalamud.Test.Game.Tooltip;

using Xunit;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public class TooltipSelfTestTests
{
    [Fact]
    public void ClosingDuringHoverReleasesListenersAndResetsTheTooltipStep()
    {
        using var fixture = new TooltipFixture();
        var test = new TooltipSelfTestStep();
        var scope = (TooltipPluginScoped)typeof(TooltipSelfTestStep)
            .GetMethod("CreateFakeScopedService", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(test, null)!;
        scope.RegisterListener(TooltipType.Item, (_, _) => { });
        scope.UserHidden = true;
        fixture.Config.EnsureTooltipOrder(TooltipPluginScoped.InternalSourceName);
        Assert.Single(fixture.Service.EventListeners);

        // Set up the waiting state without drawing ImGui or printing an in-game chat link.
        var step = SelfTestWithResults.FromDalamudStep(test);
        typeof(SelfTestWithResults).GetProperty(nameof(step.Result))!.SetValue(step, SelfTestStepResult.Waiting);
        CloseDuring(step);

        Assert.Empty(fixture.Service.EventListeners);
        Assert.Empty(fixture.Config.TooltipOrder);
        Assert.Empty(fixture.Config.TooltipIgnore);
        Assert.Equal(SelfTestStepResult.NotRan, step.Result);
    }

    [Fact]
    public void ClosingDuringAnotherStepPreservesItsProgress()
    {
        var step = SelfTestWithResults.FromDalamudStep(new WaitFramesSelfTestStep(2));
        step.DrawAndStep();
        Assert.Equal(SelfTestStepResult.Waiting, step.Result);

        CloseDuring(step);
        step.DrawAndStep();
        Assert.Equal(SelfTestStepResult.Pass, step.Result);
    }

    private static void CloseDuring(SelfTestWithResults step)
    {
        var window = new SelfTestWindow(new SelfTestRegistry());
        typeof(SelfTestWindow).GetField("currentStep", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, step);
        window.OnClose();
    }
}
