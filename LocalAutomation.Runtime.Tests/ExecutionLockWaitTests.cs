using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LocalAutomation.Core;
using TestUtilities;
using Xunit;

namespace LocalAutomation.Runtime.Tests;

public sealed class ExecutionLockWaitTests
{
    /// <summary>
    /// Confirms that a task blocked only on an execution lock should surface the explicit lock-wait state until the
    /// scheduler can actually begin executing it.
    /// </summary>
    [Fact]
    public async Task TaskWaitingForExecutionLockStaysPending()
    {
        // Arrange: two parallel tasks contend for the same lock, and branch A holds it open.
        ExecutionLock sharedLock = new("pending-lock");
        Signal releaseBranchA = new();

        // Act: start the scheduler and wait until the lock holder is definitely running.
        (ExecutionSession session, Task<OperationResult> executeTask, ExecutionTaskId branchBVisibleTaskId) =
            await StartBranchBBehindBranchALockAsync(sharedLock, releaseBranchA);

        // Assert: the visible/authored task that declared the lock should surface the explicit lock-wait state rather
        // than leaving that state hidden on the executable body task below it.
        Assert.NotEqual(default, branchBVisibleTaskId);
        ExecutionTask blockedTask = session.GetTask(branchBVisibleTaskId);
        Assert.Equal(ExecutionTaskState.WaitingForExecutionLock, blockedTask.State);

        // Cleanup: release the lock holder so the run can finish normally.
        releaseBranchA.Set();
        OperationResult result = await executeTask;

        // Assert: once the lock is released, the blocked task should still be able to complete successfully.
        Assert.Equal(ExecutionTaskOutcome.Completed, result.Outcome);
        Assert.Equal(ExecutionTaskOutcome.Completed, session.GetTask(branchBVisibleTaskId).Outcome);
    }

    /// <summary>
    /// Confirms that a task waiting only on an execution lock still has no execution timer until it actually reaches
    /// Running.
    /// </summary>
    [Fact]
    public async Task TaskWaitingForExecutionLockDoesNotStartDuration()
    {
        // Arrange: branch A holds the shared lock so branch B can only reach the explicit lock-wait state.
        ExecutionLock sharedLock = new("lock-wait-duration");
        Signal releaseBranchA = new();

        // Act: wait until branch A is definitely running so branch B is forced to remain in lock wait.
        (ExecutionSession session, Task<OperationResult> executeTask, ExecutionTaskId branchBVisibleTaskId) =
            await StartBranchBBehindBranchALockAsync(sharedLock, releaseBranchA);

        // Assert: lock wait is visible, but elapsed execution time should still be absent.
        Assert.NotEqual(default, branchBVisibleTaskId);
        ExecutionTask blockedTask = session.GetTask(branchBVisibleTaskId);
        Assert.Equal(ExecutionTaskState.WaitingForExecutionLock, blockedTask.State);
        Assert.Null(blockedTask.StartedAt);
        Assert.Null(session.GetTaskMetrics(branchBVisibleTaskId).Duration);

        // Cleanup: release the holder so the scheduler can finish and the test leaves no background work behind.
        releaseBranchA.Set();
        await executeTask;
    }

    /// <summary>
    /// Confirms that equal-priority siblings contending for the same execution lock should wait without active workers and
    /// then acquire the lock in declared order.
    /// </summary>
    [Fact]
    public async Task EqualPriorityLockWaitersStartInDeclaredOrder()
    {
        // Arrange: use three sibling child operations whose root body tasks each declare the same shared lock. The outer
        // test operation itself stays lock-free so the contention matches real production semantics more closely.
        ExecutionLock sharedLock = new("lock-admission-order");
        Signal lockHolderStarted = new();
        Signal releaseLockHolder = new();
        Signal allowSecondInsertion = new();
        Signal<ExecutionTaskId> lockWinner = new();
        ExecutionTaskId lockHolderVisibleTaskId = default;
        ExecutionTaskId firstVisibleTaskId = default;
        ExecutionTaskId secondVisibleTaskId = default;

        // Both contenders run this body, so the first reported id shows which of them got the lock first.
        Task<OperationResult> ReportLockWinner(ExecutionTaskContext context)
        {
            lockWinner.Set(context.TaskId);
            return Task.FromResult(OperationResult.Succeeded());
        }

        Operation lockHolderOperation = new ExecutionTestCommon.InlineOperation(
            root =>
            {
                lockHolderVisibleTaskId = root.Id;
                root.WithExecutionLocks(sharedLock).Run(RuntimeTestUtilities.RunUntilReleased(lockHolderStarted, releaseLockHolder));
            },
            operationName: "Lock Holder Child Operation");

        Operation firstOperation = new ExecutionTestCommon.InlineOperation(
            root =>
            {
                firstVisibleTaskId = root.Id;
                root.WithExecutionLocks(sharedLock).Run(ReportLockWinner);
            },
            operationName: "First Child Operation");

        Operation secondOperation = new ExecutionTestCommon.InlineOperation(
            root =>
            {
                secondVisibleTaskId = root.Id;
                root.WithExecutionLocks(sharedLock).Run(ReportLockWinner);
            },
            operationName: "Second Child Operation");

        Operation operation = new RuntimeTestUtilities.InlineOperation(root =>
        {
            root.Children(ExecutionChildMode.Parallel, scope =>
            {
                scope.Task("Lock Holder")
                    .Run(context => context.RunChildAsync(lockHolderOperation));
                scope.Task("First")
                    .Run(async context =>
                    {
                        await lockHolderStarted.WaitAsync(seconds: 5);
                        await context.RunChildAsync(firstOperation);
                    });
                scope.Task("Second")
                    .Run(async context =>
                    {
                        await allowSecondInsertion.WaitAsync(seconds: 5);
                        await context.RunChildAsync(secondOperation);
                    });
            });
        });

        // Act: start the scheduler, wait until the lock-holder child operation owns the shared lock, then insert the
        // second contender only after the declared-first contender is already waiting for that lock.
        (ExecutionSession session, Task<OperationResult> executeTask) = RuntimeTestUtilities.Start(operation);
        try
        {
            await lockHolderStarted.WaitAsync(seconds: 1);
            await session.WaitForStartAsync(lockHolderVisibleTaskId, seconds: 1);
            await session.WaitForLockWaitAsync(
                () => firstVisibleTaskId,
                seconds: 1,
                "Timed out waiting for the declared-first contender to enter explicit lock wait.");
            allowSecondInsertion.Set();
            await session.WaitForLockWaitAsync(
                () => secondVisibleTaskId,
                seconds: 1,
                "Timed out waiting for the declared-second contender to enter explicit lock wait.");

            // Assert: both contenders are lock waiters, and neither owns an active worker before the lock is available.
            Assert.NotEqual(default, firstVisibleTaskId);
            Assert.NotEqual(default, secondVisibleTaskId);
            ExecutionTask firstVisibleTask = session.GetTask(firstVisibleTaskId);
            ExecutionTask secondVisibleTask = session.GetTask(secondVisibleTaskId);
            Assert.Equal(ExecutionTaskState.WaitingForExecutionLock, firstVisibleTask.State);
            Assert.False(firstVisibleTask.HasActiveExecution);
            Assert.Equal(ExecutionTaskState.WaitingForExecutionLock, secondVisibleTask.State);
            Assert.False(secondVisibleTask.HasActiveExecution);

            // Assert: once the lock is released, equal-priority waiters should acquire in first-registration order.
            releaseLockHolder.Set();
            ExecutionTaskId winnerTaskId = await lockWinner.WaitAsync(seconds: 1);
            Assert.Equal(firstVisibleTaskId, winnerTaskId);
        }
        finally
        {
            // Cleanup: always release the lock holder so a failing assertion does not leave background work running.
            allowSecondInsertion.Set();
            releaseLockHolder.Set();
            await executeTask;
        }
    }

    /// <summary>
    /// Confirms that an execution lock declared on a container task behaves as reservation coverage for the open subtree,
    /// so an outside same-lock contender waits until the child work completes.
    /// </summary>
    [Fact]
    public async Task ContainerExecutionLockReservationBlocksOutsideSameKeyContender()
    {
        // Arrange: the container declares the shared lock, while its child keeps the subtree open with long-running work.
        ExecutionLock sharedLock = new("container-scope-lock");
        Signal childStarted = new();
        Signal releaseChild = new();
        Signal contenderStarted = new();
        Signal releaseContender = new();
        ExecutionTaskId contenderTaskId = default;

        Operation operation = new RuntimeTestUtilities.InlineOperation(root =>
        {
            root.Children(ExecutionChildMode.Parallel, scope =>
            {
                scope.Task("Locked Parent")
                    .WithExecutionLocks(sharedLock)
                    .Children(children =>
                    {
                        children.Task("Child Work")
                            .Run(RuntimeTestUtilities.RunUntilReleased(childStarted, releaseChild));
                    });

                scope.Task("Same-Lock Contender", out contenderTaskId)
                    .WithExecutionLocks(sharedLock)
                    .Run(RuntimeTestUtilities.RunUntilReleased(contenderStarted, releaseContender));
            });
        });

        // Act: start the child work, then wait until the outside contender either blocks correctly or runs unexpectedly.
        (ExecutionSession session, Task<OperationResult> executeTask) = RuntimeTestUtilities.Start(operation);

        try
        {
            await childStarted.WaitAsync(seconds: 1);
            await RuntimeTestUtilities.WaitForConditionAsync(
                () => contenderStarted.IsSet
                    || session.GetTask(contenderTaskId).State == ExecutionTaskState.WaitingForExecutionLock,
                TimeSpan.FromSeconds(1),
                "Timed out waiting for the same-lock contender to either run or enter lock wait.");

            // Assert: the outside contender stays blocked while the container subtree holds reservation coverage.
            Assert.False(contenderStarted.IsSet);
            Assert.Equal(ExecutionTaskState.WaitingForExecutionLock, session.GetTask(contenderTaskId).State);
        }
        finally
        {
            // Cleanup: release both gates so a red assertion cannot strand the background scheduler.
            releaseChild.Set();
            releaseContender.Set();
            await executeTask;
        }
    }

    /// <summary>
    /// Confirms that a task fails when waiting for child-operation work whose execution-lock closure is not covered by
    /// the parent's declared lock set.
    /// </summary>
    [Fact]
    public async Task TaskFailsWhenWaitingForChildOperationWithUncoveredExecutionLock()
    {
        // Arrange: the parent declares one protected resource while the inserted child operation needs a different one.
        ExecutionLock workspaceLock = new("exclusive-parent-workspace");
        ExecutionLock buildLock = new("exclusive-parent-child-build");
        ExecutionTaskId parentTaskId = default;
        Operation childOperation = new ExecutionTestCommon.InlineOperation(
            childRoot =>
            {
                // The child represents real protected work that must acquire its own lock before running.
                childRoot.WithExecutionLocks(buildLock).Run(() => Task.CompletedTask);
            },
            operationName: "Locked Child Operation");

        Operation operation = new RuntimeTestUtilities.InlineOperation(root =>
        {
            root.Children(scope =>
            {
                scope.Task("Exclusive-Lock Parent", out parentTaskId)
                    .WithExecutionLocks(workspaceLock)
                    /* A task that parks declared locks for child work must cover every lock key the inserted
                       child operation can need. */
                    .Run(context => context.RunChildAsync(childOperation));
            });
        });

        // Act: run the real scheduler so dynamic child insertion follows the production runtime path.
        (_, ExecutionSession session, OperationResult result) = await RuntimeTestUtilities.ExecuteAsync(operation);

        // Assert: partial parent lock coverage should fail before the child waits under an unsafe reservation.
        Assert.NotEqual(default, parentTaskId);
        Assert.Equal(ExecutionTaskOutcome.Failed, result.Outcome);
        Assert.Equal(ExecutionTaskOutcome.Failed, session.GetTask(parentTaskId).Outcome);
    }

    /// <summary>
    /// Confirms that releasing a shared execution lock wakes the waiting lock consumer promptly even when a higher-priority
    /// lock-free follow-up task begins long synchronous setup work in the same scheduler pass.
    /// </summary>
    [Fact]
    public async Task WaitingTaskStartsPromptlyAfterExecutionLockRelease()
    {
        /* Apply the shared lock only to the direct lock holder and waiting task so the higher-priority follow-up work
           remains lock-free in a separate child operation. That makes lock release and follow-up readiness happen on the
           same completed task without a parent waiting on its own same-lock child operation. */
        ExecutionLock sharedLock = new("lock-release-wakeup-lock");
        Signal lockHolderStarted = new();
        Signal releaseLockHolder = new();
        Signal releaseFollowUp = new();
        Signal<ExecutionTaskId> waitingTaskStarted = new();
        Signal followUpStarted = new();
        Signal releaseWaitingTask = new();
        ExecutionTaskId waitingVisibleTaskId = default;
        ExecutionTaskId waitingTaskId = default;
        ExecutionTaskId lockHolderTaskId = default;
        Operation blockingFollowUpOperation = new ExecutionTestCommon.InlineOperation(
            root =>
            {
                /* Child operations still need one explicit child task beneath their root before authored sequential
                   siblings can be declared. The blocking startup task is the actual scheduler contender; the dependents
                   only increase its downstream-work priority once the lock holder finishes. */
                root.Children(childScope =>
                {
                    childScope.Task("Blocking Startup")
                        .Run(_ =>
                        {
                            followUpStarted.Set();
                            releaseFollowUp.WaitAsync(seconds: 5).Wait();
                            return Task.FromResult(OperationResult.Succeeded());
                        })
                        .Then("Long Lock-Free Follow-up Dependent 1")
                        .Run(() => Task.CompletedTask)
                        .Then("Long Lock-Free Follow-up Dependent 2")
                        .Run(() => Task.CompletedTask)
                        .Then("Long Lock-Free Follow-up Dependent 3")
                        .Run(() => Task.CompletedTask);
                });
            },
            operationName: "Blocking Follow-Up Child Operation");

        Operation operation = new RuntimeTestUtilities.InlineOperation(root =>
        {
            root.Children(ExecutionChildMode.Parallel, scope =>
            {
                scope.Task("Lock Holder")
                    .WithExecutionLocks(sharedLock)
                    .Run(RuntimeTestUtilities.RunUntilReleased(lockHolderStarted, releaseLockHolder), out lockHolderTaskId);

                /* This host task has no body of its own. Its scoped child operation stays lock-free, but it becomes ready
                   from the same lock-holder completion that frees the waiting task's shared lock. */
                scope.Task("Long Lock-Free Follow-up")
                    .After(lockHolderTaskId)
                    .Children(followUpScope =>
                    {
                        followUpScope.AddChildOperation(
                            blockingFollowUpOperation,
                            () =>
                            {
                                OperationParameters parameters = blockingFollowUpOperation.CreateParameters();
                                parameters.Target = new ExecutionTestCommon.TestTarget();
                                return parameters;
                            });
                    });

                scope.Task("Waiting Task", out waitingVisibleTaskId)
                    .WithExecutionLocks(sharedLock)
                    .Run(RuntimeTestUtilities.ReportIdUntilReleased(waitingTaskStarted, releaseWaitingTask), out waitingTaskId);
            });
        });

        /* The waiting task is already ready from the start but cannot acquire the shared lock while the lock holder
           runs. Once the lock holder completes, the scheduler should retry the waiting task promptly even though the
           higher-priority lock-free follow-up becomes ready in the same scheduler pass. */
        (ExecutionSession session, Task<OperationResult> executeTask) = RuntimeTestUtilities.Start(operation);

        await lockHolderStarted.WaitAsync(seconds: 5);
        Assert.NotEqual(default, waitingVisibleTaskId);
        ExecutionTask waitingTask = session.GetTask(waitingVisibleTaskId);
        Assert.Equal(ExecutionTaskState.WaitingForExecutionLock, waitingTask.State);

        releaseLockHolder.Set();

        /* The waiting task should start promptly after the lock-holder body releases the shared lock even though the
           higher-priority follow-up task has already begun synchronous setup work. */
        TimeoutException? startTimeout = null;
        ExecutionTaskId startedTaskId = default;
        try
        {
            await followUpStarted.WaitAsync(seconds: 1);
            startedTaskId = await waitingTaskStarted.WaitAsync(seconds: 1);
        }
        catch (TimeoutException ex)
        {
            startTimeout = ex;
        }
        finally
        {
            releaseFollowUp.Set();
            releaseWaitingTask.Set();
        }

        OperationResult result = await executeTask;

        Assert.True(followUpStarted.IsSet, "The synchronous lock-free follow-up never started.");
        Assert.Null(startTimeout);
        Assert.Equal(waitingVisibleTaskId, startedTaskId);
        Assert.Equal(ExecutionTaskOutcome.Completed, result.Outcome);
    }

    /// <summary>
    /// Confirms that a second session blocked only by an execution lock held by another live session remains pending
    /// instead of being marked skipped before that lock is released.
    /// </summary>
    [Fact]
    public async Task SecondSessionStaysPendingWhileAnotherSessionHoldsExecutionLock()
    {
        /* Each session contains one body task that declares the same shared execution lock. Session A keeps the lock open
           until the test releases it, while session B should remain non-terminal and pending until that happens. */
        ExecutionLock sharedLock = new("cross-session-lock");
        Signal sessionAStarted = new();
        Signal releaseSessionA = new();
        Signal sessionBStarted = new();
        Signal releaseSessionB = new();
        ExecutionTaskId sessionABodyTaskId = default;
        ExecutionTaskId sessionBBodyTaskId = default;

        Operation operationA = new RuntimeTestUtilities.InlineOperation(root =>
        {
            root.Children(scope =>
            {
                scope.Task("Body").WithExecutionLocks(sharedLock).Run(RuntimeTestUtilities.RunUntilReleased(sessionAStarted, releaseSessionA), out sessionABodyTaskId);
            });
        });

        Operation operationB = new RuntimeTestUtilities.InlineOperation(root =>
        {
            root.Children(scope =>
            {
                scope.Task("Body").WithExecutionLocks(sharedLock).Run(RuntimeTestUtilities.RunUntilReleased(sessionBStarted, releaseSessionB), out sessionBBodyTaskId);
            });
        });

        /* Start session A first so it definitely holds the shared lock before session B begins. Session B should then be
           blocked only by that external lock holder. */
        (ExecutionPlan _, ExecutionSession sessionA, ExecutionPlanScheduler schedulerA) = RuntimeTestUtilities.CreateRuntime(operationA);
        (ExecutionPlan _, ExecutionSession sessionB, ExecutionPlanScheduler schedulerB) = RuntimeTestUtilities.CreateRuntime(operationB);
        Task<OperationResult> executeSessionA = schedulerA.ExecuteAsync(CancellationToken.None);
        await sessionAStarted.WaitAsync(seconds: 1);
        await sessionA.WaitForStartAsync(sessionABodyTaskId, seconds: 1);

        Task<OperationResult> executeSessionB = schedulerB.ExecuteAsync(CancellationToken.None);

        try
        {
            /* Release session A and wait for it to finish so the shared execution lock becomes available again. Session B
               keeps its own body blocked on a separate gate, which means a correct implementation should start session B
               promptly after the release without allowing the session to complete yet. */
            releaseSessionA.Set();
            await executeSessionA;

            ExecutionTask sessionBBodyTask = sessionB.GetTask(sessionBBodyTaskId);
            await sessionB.WaitForStartAsync(sessionBBodyTaskId, seconds: 1);
            Assert.False(sessionB.Completion.IsCompleted);
            Assert.Null(sessionB.Outcome);
            Assert.Equal(ExecutionTaskState.Running, sessionBBodyTask.State);
            Assert.Null(sessionBBodyTask.Outcome);
        }
        finally
        {
            /* Cleanup releases any remaining body gates and lets both schedulers drain. The assertions above remain the
               only intended failure point. */
            releaseSessionA.Set();
            releaseSessionB.Set();
            await Task.WhenAny(executeSessionA, Task.Delay(TimeSpan.FromSeconds(1)));
            await Task.WhenAny(executeSessionB, Task.Delay(TimeSpan.FromSeconds(1)));
        }
    }

    /// <summary>
    /// Starts two parallel branches that declare the same lock, and returns when branch A runs and holds it. Branch B
    /// cannot start until the test releases branch A.
    /// </summary>
    private static async Task<(ExecutionSession session, Task<OperationResult> executeTask, ExecutionTaskId branchBVisibleTaskId)> StartBranchBBehindBranchALockAsync(
        ExecutionLock sharedLock,
        Signal releaseBranchA)
    {
        Signal branchAStarted = new();
        ExecutionTaskId branchATaskId = default;
        ExecutionTaskId branchBVisibleTaskId = default;

        Operation operation = new RuntimeTestUtilities.InlineOperation(root =>
        {
            root.Children(ExecutionChildMode.Parallel, scope =>
            {
                scope.Task("Branch A").WithExecutionLocks(sharedLock).Run(RuntimeTestUtilities.RunUntilReleased(branchAStarted, releaseBranchA), out branchATaskId);
                scope.Task("Branch B", out branchBVisibleTaskId).WithExecutionLocks(sharedLock).Run(_ => Task.FromResult(OperationResult.Succeeded()));
            });
        });

        (ExecutionSession session, Task<OperationResult> executeTask) = RuntimeTestUtilities.Start(operation);
        await branchAStarted.WaitAsync(seconds: 1);
        await session.WaitForStartAsync(branchATaskId, seconds: 1);
        return (session, executeTask, branchBVisibleTaskId);
    }
}
