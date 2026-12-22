using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Execution;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed partial class RunTests
{
    private static RunSession WithLifecycle(IClock clock, Action poll, IClock? condition = null)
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
    [InlineData(1, 5000, RunReason.MaxDuration, ResultStatus.TimedOut)]
    [InlineData(2, 5000, RunReason.MaxDuration, ResultStatus.TimedOut)]
    [InlineData(1, 4998, RunReason.InvalidContract, ResultStatus.Invalid)]
    [InlineData(2, 4998, RunReason.InvalidContract, ResultStatus.Invalid)]
    [InlineData(2, 4999, RunReason.GoalSatisfied, ResultStatus.Passed)]
    public void LifecycleClockBeforePrimaryParticipatesInTheSameUnit(
        int probe, int time, RunReason expected, ResultStatus status)
    {
        var clock = new Clock();
        int calls = 0;
        bool armed = false;
        var run = WithLifecycle(clock, () => { if (armed && ++calls == probe) clock.At(time); });
        clock.At(4999);
        armed = true;
        var primary = run.Evaluate(Unit(), clock.Elapsed)!;
        Assert.Equal(expected, primary.Cause.Reason);
        Assert.Equal(status, primary.Status);
        Assert.True(run.GoalVerified);
        Assert.Single(run.Events, e => e.Reason == RunReason.GoalSatisfied);
        Assert.Single(run.Events, e => e.Reason == expected);
        if (expected == RunReason.InvalidContract)
        {
            Assert.Equal(RunOrigin.Clock, primary.Cause.Origin);
            Assert.Contains(run.Exceptions, e => e.Type == "System.InvalidOperationException");
        }
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task StalledClockAfterLifecycleCannotBlockInterruptionOrPublishLateSuccess(int probe)
    {
        using var clock = new OwnerReadBarrierClock();
        int calls = 0;
        var run = WithLifecycle(clock, () => { if (++calls == probe) clock.ArmOwner(); }, new Clock());
        var evaluating = RunBlockingFixture(() => run.Evaluate(Unit(), TimeSpan.Zero));
        try
        {
            await clock.Entered.Task.WaitAsync(TimeSpan.FromSeconds(1));
            var result = await RunBlockingFixture(() => run.Evaluate(cancelled: true)).WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(RunReason.Cancelled, result!.Cause.Reason);
            Assert.True(run.GoalVerified);
            Assert.Single(run.Events, e => e.Reason == RunReason.GoalSatisfied);
            Assert.False(evaluating.IsCompleted);
            var events = run.Events.ToArray();
            clock.Resume.Set();
            Assert.Same(result, await evaluating.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.Equal(events, run.Events);
            Assert.Equal(probe, calls);
        }
        finally
        {
            clock.Resume.Set();
            await evaluating.WaitAsync(TimeSpan.FromSeconds(1));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LifecycleClockBeforePrimaryChecksOpenDeadlinesWithoutAGoal(bool sent)
    {
        var clock = new Clock();
        bool armed = false;
        var run = WithLifecycle(clock, () => { if (armed) clock.At(sent ? 1000 : 5000); });
        if (sent)
        {
            var operation = run.ApproveOperation(1, run.Limits.WaitTimeout)!;
            operation.BeginDispatch(0);
            operation.Actions!.ConfirmSent(0);
        }
        clock.At(sent ? 999 : 4999);
        armed = true;
        var primary = run.Evaluate();
        Assert.NotNull(primary);
        Assert.Equal(sent ? RunReason.ActionUnconfirmed : RunReason.MaxDuration, primary.Cause.Reason);
        if (sent) Assert.Single(run.Events, e => e.Reason == RunReason.WaitExpired && e.Origin == RunOrigin.Host);
        Assert.False(run.GoalVerified);
    }

    [Fact]
    public void ConditionClockBeforePrimaryCannotCarrySuccessPastTheRealDeadline()
    {
        var clock = new Clock();
        var condition = new BlockingConditionClock(clock, 5000);
        var run = new RunSession(Limits(), clock, condition, Condition());
        run.BeginPreparation();
        run.BeginRunning();
        clock.At(4999);
        condition.Block = true;
        var primary = run.Evaluate(Unit(), clock.Elapsed)!;
        Assert.Equal(RunReason.MaxDuration, primary.Cause.Reason);
        Assert.True(run.GoalVerified);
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

    [Theory]
    [InlineData("arm")]
    [InlineData("certify")]
    [InlineData("start")]
    [InlineData("certified-start")]
    public void ConditionClockBeforeRunningCannotOverrunPreparation(string stage)
    {
        var clock = new Clock();
        var condition = new BlockingConditionClock(clock, 1000);
        var run = new RunSession(Limits(), clock, condition, Condition());
        run.BeginPreparation();
        var capture = stage is "certified-start" or "certify" ? run.ArmRunningBoundary() : null;
        RunStartBoundary CertifyBoundary() => capture!.Certify(capture.RequestId, TimeSpan.Zero,
            new(TimeSpan.Zero, Unit("false"), Unit("false")), "deadline-probe", true);
        var boundary = stage == "certified-start" ? CertifyBoundary() : null;
        clock.At(999);
        condition.Block = true;
        var error = Assert.Throws<TimeoutException>(() =>
        {
            if (stage == "arm") run.ArmRunningBoundary();
            else if (stage == "certify") CertifyBoundary();
            else if (stage == "start") run.BeginRunning();
            else run.BeginRunning(boundary!);
        });
        Assert.Equal("PreparationDeadlineReached", error.Message);
        Assert.Equal(ExecutionState.Preparing, run.State);
        Assert.False(run.GoalVerified);
        Assert.Null(run.RunningOrigin);
        Assert.Equal(RunReason.PreparationTimeout, run.Evaluate()!.Cause.Reason);
    }

    private sealed class BlockingConditionClock(Clock real, int advanceTo = 250) : IClock
    {
        public bool Block { get; set; }
        public TimeSpan Elapsed
        {
            get
            {
                if (Block) real.At(advanceTo);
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
