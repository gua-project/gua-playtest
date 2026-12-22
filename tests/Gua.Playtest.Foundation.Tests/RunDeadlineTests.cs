using Gua.Playtest.Core;
using Gua.Playtest.Runner.Execution;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed partial class RunTests
{
    private static RunSession WithLifecycle(Clock clock, Action poll, IClock? condition = null)
    {
        var run = new RunSession(Limits(), clock, condition ?? clock, Condition());
        run.BeginPreparation();
        var capture = run.ArmRunningBoundary();
        var boundary = capture.Certify(capture.RequestId, clock.Elapsed,
            new(clock.Elapsed, Unit("false"), Unit("false")), "deadline-probe", true);
        boundary.InitialLifecycleFailure = () => { poll(); return null; };
        run.BeginRunning(boundary);
        return run;
    }

    [Theory]
    [InlineData("single")]
    [InlineData("last-offset")]
    [InlineData("release")]
    public void LifecycleProbeCannotCarryDispatchAcrossResultDeadline(string kind)
    {
        var clock = new Clock();
        int calls = 0;
        bool armed = false;
        var run = WithLifecycle(clock, () => { if (armed && ++calls == 2) clock.At(1000); });
        int index = kind == "release" ? 1 : 0;
        var operation = kind == "single" ? run.ApproveOperation(1, run.Limits.WaitTimeout)!
            : run.ApproveReplay(index + 1, run.Limits.WaitTimeout, SegmentWindow.FromOffsets(index == 1 ? 0 : 100, 100))!;
        if (index == 1)
        {
            operation.BeginDispatch(0);
            operation.Actions!.ConfirmSent(0);
        }
        clock.At(999);
        armed = true;
        var error = Assert.Throws<InvalidOperationException>(() => operation.BeginDispatch(index));
        Assert.Equal("OperationClosed", error.Message);
        Assert.Equal(operation.ResultDeadline, clock.Elapsed);
        Assert.Equal(DeliveryState.Reserved, operation.Actions!.Deliveries[index]);
        operation.Complete();
        Assert.Equal(DeliveryState.NotSent, operation.Actions.Deliveries[index]);
        Assert.Equal(new BudgetSnapshot(index, 0, 0, 1, 0), run.Budget.Snapshot);
        if (index == 1) Assert.Equal(DeliveryState.Sent, operation.Actions.Deliveries[0]);
    }

    [Theory]
    [InlineData("planner")]
    [InlineData("action")]
    [InlineData("observation")]
    public void LifecycleProbeCannotSpendBudgetAtTheGlobalDeadline(string kind)
    {
        var clock = new Clock();
        var run = WithLifecycle(clock, () => clock.At(5000));
        if (kind == "planner") Assert.Null(run.RequestPlanner(recovering: true));
        else if (kind == "action") Assert.Null(run.ApproveOperation(1, run.Limits.WaitTimeout));
        else Assert.Null(run.ApproveObservation(run.Limits.WaitTimeout));
        Assert.Equal(new BudgetSnapshot(0, 0, 0, 0, 0), run.Budget.Snapshot);
        Assert.Equal(RunReason.MaxDuration, run.Evaluate()!.Cause.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LifecycleProbeCannotOutliveAPlannerPermit(bool confirmed)
    {
        var clock = new Clock();
        bool armed = false;
        var run = WithLifecycle(clock, () => { if (armed) clock.At(confirmed ? 2000 : 1000); });
        var permit = run.RequestPlanner()!;
        if (confirmed) Assert.True(permit.ConfirmResponse());
        armed = true;
        Assert.Null(permit.Approve(1, run.Limits.WaitTimeout));
        Assert.Equal(new BudgetSnapshot(0, 0, 1, 0, 0), run.Budget.Snapshot);
        Assert.Equal(confirmed ? RunReason.WaitExpired : RunReason.PlannerTimeout, run.Evaluate()!.Cause.Reason);
    }

    [Fact]
    public void ElapsedWaitStartsAfterTheLifecycleProbe()
    {
        var clock = new Clock();
        bool armed = false;
        var run = WithLifecycle(clock, () => { if (armed) clock.At(100); });
        var permit = run.RequestPlanner()!;
        armed = true;
        var wait = permit.ApproveElapsedWait(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200))!;
        Assert.False(wait.ConfirmResult());
        clock.At(150);
        Assert.True(wait.ConfirmResult());
        Assert.Equal(TimeSpan.FromMilliseconds(350), wait.NextDeadline);
    }

    private sealed class BlockingConditionClock(Clock real) : IClock
    {
        public bool Block { get; set; }
        public TimeSpan Elapsed
        {
            get
            {
                if (Block) real.At(250);
                return real.Elapsed;
            }
        }
        public ValueTask DelayAsync(TimeSpan duration, CancellationToken token) => real.DelayAsync(duration, token);
    }

    [Fact]
    public void SynchronousConditionReadCannotConfirmAnElapsedWaitAtItsRealDeadline()
    {
        var real = new Clock();
        var condition = new BlockingConditionClock(real);
        var run = WithLifecycle(real, () => { }, condition);
        var wait = run.RequestPlanner()!.ApproveElapsedWait(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200))!;
        condition.Block = true;
        Assert.False(wait.ConfirmResult());
        Assert.False(wait.ResultConfirmed);
        Assert.Equal(wait.ResultDeadline, real.Elapsed);
        wait.Complete();
        Assert.Equal(RunReason.WaitExpired, run.Evaluate()!.Cause.Reason);
    }
}
