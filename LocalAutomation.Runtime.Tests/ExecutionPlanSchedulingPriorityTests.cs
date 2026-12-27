using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LocalAutomation.Core;
using TestUtilities;
using Xunit;

namespace LocalAutomation.Runtime.Tests;

public sealed class ExecutionPlanSchedulingPriorityTests
{
    /// <summary>
    /// Confirms that equally ready sibling body tasks start in declared order when a shared lock forces the scheduler to
    /// choose exactly one winner first.
    /// </summary>
    [Fact]
    public async Task ReadySiblingBodiesStartInDeclaredOrder()
    {
        await AssertDeclaredFirstSiblingStartsFirstAsync("declared-order-lock");
    }

    /// <summary>
    /// Confirms that the same declared-first sibling keeps winning across fresh plan builds, which would fail if the
    /// scheduler were still tie-breaking equally ready work by random task id.
    /// </summary>
    [Fact]
    public async Task ReadySiblingBodiesStayDeterministicAcrossFreshPlans()
    {
        /* Each run rebuilds the same parallel sibling shape so fresh task ids cannot affect the winner. Every fresh plan
           build should still prefer the declared-first sibling. */
        for (int runIndex = 0; runIndex < 10; runIndex += 1)
        {
            await AssertDeclaredFirstSiblingStartsFirstAsync($"determinism-lock-{runIndex}");
        }
    }

    /// <summary>
    /// Builds and runs one fresh plan with two sibling bodies that share a lock, and asserts that the declared-first body
    /// starts first.
    /// </summary>
    private static async Task AssertDeclaredFirstSiblingStartsFirstAsync(string lockName)
    {
        // Arrange: first and second are equally ready, but a shared lock means only one body can actually start first.
        ExecutionLock sharedLock = new(lockName);
        Signal<ExecutionTaskId> firstStarted = new();
        Signal releaseWinner = new();
        ExecutionTaskId firstTaskId = default;
        ExecutionTaskId secondTaskId = default;

        Operation operation = new RuntimeTestUtilities.InlineOperation(root =>
        {
            root.Children(ExecutionChildMode.Parallel, scope =>
            {
                scope.Task("First")
                    .WithExecutionLocks(sharedLock)
                    .Run(RuntimeTestUtilities.ReportIdUntilReleased(firstStarted, releaseWinner), out firstTaskId);
                scope.Task("Second")
                    .WithExecutionLocks(sharedLock)
                    .Run(RuntimeTestUtilities.ReportIdUntilReleased(firstStarted, releaseWinner), out secondTaskId);
            });
        });

        // Act: execute once and capture whichever sibling body actually acquires the shared lock and starts first.
        (_, Task<OperationResult> executeTask) = RuntimeTestUtilities.Start(operation);
        ExecutionTaskId winnerTaskId = await firstStarted.WaitAsync(seconds: 1);
        releaseWinner.Set();
        OperationResult result = await executeTask;

        // Assert: declared-first work should win the shared lock and the overall run still completes successfully.
        Assert.NotEqual(default, firstTaskId);
        Assert.NotEqual(default, secondTaskId);
        Assert.Equal(firstTaskId, winnerTaskId);
        Assert.Equal(ExecutionTaskOutcome.Completed, result.Outcome);
    }

    /// <summary>
    /// Confirms that when multiple ready tasks are blocked on the same execution lock, the scheduler should prefer the
    /// task that unlocks more downstream work after it completes.
    /// </summary>
    [Fact]
    public async Task LockReleasePrefersTaskWithMoreDownstreamWork()
    {
        // Arrange: hold the shared lock inside one running branch first, then insert the real contenders only after that
        // lock holder is definitely active so lock release is observed through ordinary scheduler completion flow.
        ExecutionLock sharedLock = new("dependent-priority-lock");
        Signal lockHolderStarted = new();
        Signal releaseLockHolder = new();
        Signal<ExecutionTaskId> contenderWinner = new();
        Signal releaseWinner = new();
        ExecutionTaskId branchAChildBodyTaskId = default;
        ExecutionTaskId branchBChildBodyTaskId = default;

        Operation operation = new RuntimeTestUtilities.InlineOperation(root =>
        {
            root.Children(ExecutionChildMode.Parallel, scope =>
            {
                scope.Task("Lock Holder")
                    .Run(async context =>
                    {
                        Operation lockHolderOperation = new ExecutionTestCommon.InlineOperation(
                            lockHolderRoot =>
                            {
                                lockHolderRoot
                                    .WithExecutionLocks(sharedLock)
                                    .Run(RuntimeTestUtilities.RunUntilReleased(lockHolderStarted, releaseLockHolder));
                            },
                            operationName: "Lock Holder Child Operation");

                        await context.RunChildAsync(lockHolderOperation);
                    });

                scope.Task("Expand Contenders")
                    .Run(async context =>
                    {
                        await lockHolderStarted.WaitAsync(seconds: 5);

                        /* Insert both same-lock contenders only after the lock holder already owns the shared lock. */
                        Operation contendersOperation = new ExecutionTestCommon.InlineOperation(
                            contenderRoot =>
                            {
                                contenderRoot.Children(ExecutionChildMode.Parallel, parallel =>
                                {
                                    parallel.Task("Branch A")
                                        .WithExecutionLocks(sharedLock)
                                        .Run(RuntimeTestUtilities.ReportIdUntilReleased(contenderWinner, releaseWinner), out branchAChildBodyTaskId);

                                    parallel.Task("Branch B")
                                        .WithExecutionLocks(sharedLock)
                                        .Run(RuntimeTestUtilities.ReportIdUntilReleased(contenderWinner, releaseWinner), out branchBChildBodyTaskId)
                                        .Then("Branch B Dependent")
                                        .Run(() => Task.CompletedTask);
                                });
                            },
                            operationName: "Contenders Child Operation");

                        await context.RunChildAsync(contendersOperation);
                    });
            });
        });

        // Act: wait until the lock holder definitely owns the shared lock and both contender bodies have been inserted,
        // then release the lock-holder branch and capture which waiting contender starts first.
        (ExecutionSession session, Task<OperationResult> executeTask) = RuntimeTestUtilities.Start(operation);
        ExecutionTaskId winnerTaskId;
        try
        {
            await lockHolderStarted.WaitAsync(seconds: 5);
            await RuntimeTestUtilities.WaitForConditionAsync(
                () => session.HasTask(branchAChildBodyTaskId) && session.HasTask(branchBChildBodyTaskId),
                TimeSpan.FromSeconds(5),
                "Timed out waiting for both lock contenders to reach the shared-lock boundary.");

            releaseLockHolder.Set();
            winnerTaskId = await contenderWinner.WaitAsync(seconds: 1);
        }
        finally
        {
            releaseLockHolder.Set();
            releaseWinner.Set();
        }

        OperationResult result = await executeTask;

        // Assert: the contender with more downstream work should win the lock once it is released.
        Assert.NotEqual(default, branchAChildBodyTaskId);
        Assert.NotEqual(default, branchBChildBodyTaskId);
        Assert.Equal(branchBChildBodyTaskId, winnerTaskId);
        Assert.Equal(ExecutionTaskOutcome.Completed, result.Outcome);
    }

    /// <summary>
    /// Confirms that lock release should rank all currently waiting contenders instead of committing to the contender that
    /// reached the lock boundary first.
    /// </summary>
    [Fact]
    public async Task LockReleaseReprioritizesLaterHigherPriorityContender()
    {
        // Arrange: keep the shared lock held while a lower-priority contender reaches the lock boundary first.
        ExecutionLock sharedLock = new("reprioritize-lock-release");
        Signal lockHolderStarted = new();
        Signal releaseLockHolder = new();
        Signal allowHigherPriorityInsertion = new();
        Signal<ExecutionTaskId> lockWinner = new();
        Signal releaseWinner = new();
        ExecutionTaskId lowerPriorityBodyTaskId = default;
        ExecutionTaskId higherPriorityBodyTaskId = default;

        // Arrange: the lower-priority child has no downstream work after it wins the lock.
        Operation lowerPriorityOperation = new ExecutionTestCommon.InlineOperation(
            childRoot =>
            {
                childRoot.Child("Lower Priority Contender")
                    .WithExecutionLocks(sharedLock)
                    .Run(RuntimeTestUtilities.ReportIdUntilReleased(lockWinner, releaseWinner), out lowerPriorityBodyTaskId);
            },
            operationName: "Lower Priority Child Operation");

        // Arrange: the later child has one dependent task, so the scheduler's existing downstream-work rule should rank it higher.
        Operation higherPriorityOperation = new ExecutionTestCommon.InlineOperation(
            childRoot =>
            {
                childRoot.Child("Higher Priority Contender")
                    .WithExecutionLocks(sharedLock)
                    .Run(RuntimeTestUtilities.ReportIdUntilReleased(lockWinner, releaseWinner), out higherPriorityBodyTaskId)
                    .Then("Higher Priority Dependent")
                    .Run(() => Task.CompletedTask);
            },
            operationName: "Higher Priority Child Operation");

        // Arrange: insert the higher-priority contender only after the lower-priority contender is already waiting.
        Operation operation = new RuntimeTestUtilities.InlineOperation(root =>
        {
            root.Children(ExecutionChildMode.Parallel, scope =>
            {
                scope.Task("Lock Holder")
                    .WithExecutionLocks(sharedLock)
                    .Run(RuntimeTestUtilities.RunUntilReleased(lockHolderStarted, releaseLockHolder));

                scope.Task("Insert Lower Priority Contender")
                    .Run(async context =>
                    {
                        await lockHolderStarted.WaitAsync(seconds: 5);
                        await context.RunChildAsync(lowerPriorityOperation);
                    });

                scope.Task("Insert Higher Priority Contender")
                    .Run(async context =>
                    {
                        await allowHigherPriorityInsertion.WaitAsync(seconds: 5);
                        await context.RunChildAsync(higherPriorityOperation);
                    });
            });
        });

        // Act: wait until both contenders exist while the original holder still owns the lock, then release the lock.
        (ExecutionSession session, Task<OperationResult> executeTask) = RuntimeTestUtilities.Start(operation);
        try
        {
            await lockHolderStarted.WaitAsync(seconds: 5);
            await session.WaitForLockWaitAsync(
                () => lowerPriorityBodyTaskId,
                seconds: 5,
                "Timed out waiting for the lower-priority contender to reach the lock boundary.");

            allowHigherPriorityInsertion.Set();
            await RuntimeTestUtilities.WaitForConditionAsync(
                () => session.HasTask(higherPriorityBodyTaskId),
                TimeSpan.FromSeconds(5),
                "Timed out waiting for the higher-priority contender to be inserted before lock release.");

            releaseLockHolder.Set();
            ExecutionTaskId winnerTaskId = await lockWinner.WaitAsync(seconds: 1);

            // Assert: lock release should choose the later higher-priority contender because it unlocks more downstream work.
            Assert.NotEqual(default, higherPriorityBodyTaskId);
            Assert.Equal(higherPriorityBodyTaskId, winnerTaskId);
        }
        finally
        {
            // Cleanup: open every gate so the scheduler can drain even while this red test is failing on the winner assertion.
            allowHigherPriorityInsertion.Set();
            releaseLockHolder.Set();
            releaseWinner.Set();
            await executeTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    /// <summary>
    /// Confirms that when multiple runtime-parallel tasks become ready together, the scheduler should start the task whose
    /// completion unlocks more downstream work before shorter sibling branches.
    /// </summary>
    [Fact]
    public async Task ReadyParallelTasksPreferMostDownstreamWorkFirst()
    {
        /* Keep the winning body task open so the first Running transition captured from the live session reflects the
           scheduler's actual start choice instead of a race between very short async bodies. */
        Signal releaseWinner = new();
        ExecutionTaskId shortBranchTaskId = default;
        ExecutionTaskId longBranchTaskId = default;
        ExecutionTaskId firstStartedTaskId = default;

        Operation operation = new RuntimeTestUtilities.InlineOperation(root =>
        {
            root.Children(ExecutionChildMode.Parallel, scope =>
            {
                scope.Task("Short Branch")
                    .Run(async _ => await releaseWinner.WaitAsync(seconds: 5), out shortBranchTaskId);

                scope.Task("Long Branch")
                    .Run(async _ => await releaseWinner.WaitAsync(seconds: 5), out longBranchTaskId)
                    .Then("Long Branch Follow-up 1")
                    .Run(() => Task.CompletedTask)
                    .Then("Long Branch Follow-up 2")
                    .Run(() => Task.CompletedTask);
            });
        });

        /* Capture the first body task that transitions to Running among the two parallel contenders. The scheduler sets
           Running synchronously when it chooses a task, so this observes start order directly without relying on titles. */
        (ExecutionPlan _, ExecutionSession session, ExecutionPlanScheduler scheduler) = RuntimeTestUtilities.CreateRuntime(operation);
        ExecutionTask shortBranchTask = session.GetTask(shortBranchTaskId);
        ExecutionTask longBranchTask = session.GetTask(longBranchTaskId);
        shortBranchTask.StateChanged += OnTaskStateChanged;
        longBranchTask.StateChanged += OnTaskStateChanged;
        Task<OperationResult> executeTask = scheduler.ExecuteAsync(CancellationToken.None);
        try
        {
            await RuntimeTestUtilities.WaitForConditionAsync(() => firstStartedTaskId != default, TimeSpan.FromSeconds(1));
        }
        finally
        {
            shortBranchTask.StateChanged -= OnTaskStateChanged;
            longBranchTask.StateChanged -= OnTaskStateChanged;
            releaseWinner.Set();
        }

        OperationResult result = await executeTask;

        Assert.NotEqual(default, shortBranchTaskId);
        Assert.NotEqual(default, longBranchTaskId);
        Assert.Equal(longBranchTaskId, firstStartedTaskId);
        Assert.Equal(ExecutionTaskOutcome.Completed, result.Outcome);

        void OnTaskStateChanged(ExecutionTask task, ExecutionTaskState state, ExecutionTaskOutcome? _)
        {
            if (state != ExecutionTaskState.Running || firstStartedTaskId != default)
            {
                return;
            }

            if (task.Id == shortBranchTaskId || task.Id == longBranchTaskId)
            {
                firstStartedTaskId = task.Id;
            }
        }
    }

    /// <summary>
    /// Confirms that lock priority still follows the outer runtime branch's downstream work when each contender is
    /// currently blocked inside an inserted child operation.
    /// </summary>
    [Fact]
    public async Task LockReleasePrefersOuterBranchWithMoreDownstreamWorkAcrossInsertedChildOperations()
    {
        /* Hold the shared lock inside one running child operation first so both branch bodies can insert their own child
           operations and block on the same lock before the scheduler has to choose one winner. */
        ExecutionLock sharedLock = new("inserted-child-dependent-priority-lock");
        Signal lockHolderStarted = new();
        Signal releaseContenderGates = new();
        Signal shortChildGateStarted = new();
        Signal longChildGateStarted = new();
        Signal releaseLockHolder = new();
        Signal<ExecutionTaskId> contenderWinner = new();
        Signal releaseWinner = new();
        ExecutionTaskId shortChildRootTaskId = default;
        ExecutionTaskId shortChildBodyTaskId = default;
        ExecutionTaskId longChildRootTaskId = default;
        ExecutionTaskId longChildBodyTaskId = default;

        Operation operation = new RuntimeTestUtilities.InlineOperation(root =>
        {
            root.Children(ExecutionChildMode.Parallel, scope =>
            {
                scope.Task("Lock Holder")
                    .Run(async context =>
                    {
                        Operation lockHolderOperation = new ExecutionTestCommon.InlineOperation(
                            lockHolderRoot =>
                            {
                                lockHolderRoot
                                    .WithExecutionLocks(sharedLock)
                                    .Run(RuntimeTestUtilities.RunUntilReleased(lockHolderStarted, releaseLockHolder));
                            },
                            operationName: "Lock Holder Child Operation");

                        await context.RunChildAsync(lockHolderOperation);
                    });

                scope.Task("Parallel Work")
                    .Children(ExecutionChildMode.Parallel, parallel =>
                    {
                        parallel.Task("Short Branch")
                            .Run(async context =>
                            {
                                await lockHolderStarted.WaitAsync(seconds: 5);

                                /* This branch has no outer follow-up work after its inserted child operation completes. */
                                Operation shortChildOperation = new ExecutionTestCommon.InlineOperation(
                                    shortChildRoot =>
                                    {
                                        shortChildRootTaskId = shortChildRoot.Id;
                                        shortChildRoot.Children(childScope =>
                                        {
                                            /* Hold both inserted child operations at the same pre-lock boundary so the
                                               scheduler must choose between two simultaneously ready contenders instead of
                                               inheriting whichever child operation happened to finish inserting first. */
                                            ExecutionTaskBuilder shortReadyGate = childScope.Task("Ready Gate");
                                            shortReadyGate.Run(RuntimeTestUtilities.RunUntilReleased(shortChildGateStarted, releaseContenderGates));

                                            shortReadyGate.Then("Lock Body")
                                                .WithExecutionLocks(sharedLock)
                                                .Run(RuntimeTestUtilities.ReportIdUntilReleased(contenderWinner, releaseWinner), out shortChildBodyTaskId);
                                        });
                                    },
                                    operationName: "Short Child Operation");

                                await context.RunChildAsync(shortChildOperation);
                            });

                        parallel.Task("Long Branch")
                            .Run(async context =>
                            {
                                await lockHolderStarted.WaitAsync(seconds: 5);

                                /* This branch should win because its visible outer task unlocks additional runtime work
                                   after the inserted child operation completes. */
                                Operation longChildOperation = new ExecutionTestCommon.InlineOperation(
                                    longChildRoot =>
                                    {
                                        longChildRootTaskId = longChildRoot.Id;
                                        longChildRoot.Children(childScope =>
                                        {
                                            /* Mirror the short branch's pre-lock gate so both concrete contenders
                                               become ready from the same explicit release point. */
                                            ExecutionTaskBuilder longReadyGate = childScope.Task("Ready Gate");
                                            longReadyGate.Run(RuntimeTestUtilities.RunUntilReleased(longChildGateStarted, releaseContenderGates));

                                            longReadyGate.Then("Lock Body")
                                                .WithExecutionLocks(sharedLock)
                                                .Run(RuntimeTestUtilities.ReportIdUntilReleased(contenderWinner, releaseWinner), out longChildBodyTaskId);
                                        });
                                    },
                                    operationName: "Long Child Operation");

                                await context.RunChildAsync(longChildOperation);
                            })
                            .Then("Long Branch Follow-up")
                            .Run(() => Task.CompletedTask);
                    });
            });
        });

        /* Wait until the lock holder definitely owns the shared lock and both inserted child operations have reached the
           same explicit pre-lock gate. That isolates the arbitration point to the scheduler's downstream-priority choice
           instead of whichever child operation happened to finish inserting first. */
        (ExecutionSession session, Task<OperationResult> executeTask) = RuntimeTestUtilities.Start(operation);
        ExecutionTaskId winnerTaskId;
        try
        {
            await lockHolderStarted.WaitAsync(seconds: 5);
            await shortChildGateStarted.WaitAsync(seconds: 5);
            await longChildGateStarted.WaitAsync(seconds: 5);
            await RuntimeTestUtilities.WaitForConditionAsync(
                () => session.HasTask(shortChildRootTaskId)
                    && session.HasTask(longChildRootTaskId)
                    && session.HasTask(shortChildBodyTaskId)
                    && session.HasTask(longChildBodyTaskId),
                TimeSpan.FromSeconds(5),
                "Timed out waiting for both inserted child operations to reach the shared-lock boundary.");

            Assert.NotEqual(default, shortChildBodyTaskId);
            Assert.NotEqual(default, longChildBodyTaskId);

            releaseContenderGates.Set();
            await RuntimeTestUtilities.WaitForConditionAsync(
                () => session.GetTask(longChildBodyTaskId).State == ExecutionTaskState.WaitingForExecutionLock
                    && session.GetTask(shortChildBodyTaskId).State == ExecutionTaskState.WaitingForExecutionLock,
                TimeSpan.FromSeconds(1),
                "Timed out waiting for both branch contenders to enter explicit lock wait.");

            /* Once both contenders are ready together, both should wait for the lock without active workers. The longer
               outer branch should still win when the lock becomes available. */
            Assert.Equal(ExecutionTaskState.WaitingForExecutionLock, session.GetTask(longChildBodyTaskId).State);
            Assert.False(session.GetTask(longChildBodyTaskId).HasActiveExecution);
            Assert.Equal(ExecutionTaskState.WaitingForExecutionLock, session.GetTask(shortChildBodyTaskId).State);
            Assert.False(session.GetTask(shortChildBodyTaskId).HasActiveExecution);

            releaseLockHolder.Set();
            winnerTaskId = await contenderWinner.WaitAsync(seconds: 1);
        }
        finally
        {
            releaseContenderGates.Set();
            releaseLockHolder.Set();
            releaseWinner.Set();
        }

        OperationResult result = await executeTask;

        /* The outer long branch should win even though the concrete lock contender is the inserted child operation body. */
        Assert.Equal(longChildBodyTaskId, winnerTaskId);
        Assert.Equal(ExecutionTaskOutcome.Completed, result.Outcome);
    }

    /// <summary>
    /// Confirms that lock priority counts downstream work unlocked when an intermediate parent scope completes.
    /// </summary>
    [Fact]
    public async Task LockReleaseCountsDownstreamWorkThroughParentScopeCompletion()
    {
        /* Keep the shared lock held while both contenders reach explicit lock wait. The older package-like contender
           unlocks follow-up work through an intermediate parent scope, while the later build-like contender sits inside
           the comparable parent scope and can be over-valued if only ancestor dependency edges are counted. */
        ExecutionLock sharedLock = new("parent-scope-downstream-priority-lock");
        Signal lockHolderStarted = new();
        Signal releaseLockHolder = new();
        Signal allowLaterBranch = new();
        Signal<ExecutionTaskId> lockWinner = new();
        Signal releaseWinner = new();
        ExecutionTaskId olderPackageTaskId = default;
        ExecutionTaskId laterBuildTaskId = default;

        Operation operation = new RuntimeTestUtilities.InlineOperation(root =>
        {
            root.Children(ExecutionChildMode.Parallel, scope =>
            {
                scope.Task("Lock Holder")
                    .WithExecutionLocks(sharedLock)
                    .Run(RuntimeTestUtilities.RunUntilReleased(lockHolderStarted, releaseLockHolder));

                ExecutionTaskBuilder contenderGate = scope.Task("Open Contenders")
                    .Run(async _ => await lockHolderStarted.WaitAsync(seconds: 5));

                scope.Task("Older Branch")
                    .After(contenderGate.Id)
                    .Children(ExecutionChildMode.Parallel, branch =>
                    {
                        /* This contender reaches the lock first and should receive credit for fanout unlocked after its
                           install/prebuild chain completes the shared-base parent scope. */
                        ExecutionTaskBuilder olderPackage = branch.Task("Older Package")
                            .WithExecutionLocks(sharedLock)
                            .Run(RuntimeTestUtilities.ReportIdUntilReleased(lockWinner, releaseWinner), out olderPackageTaskId);

                        ExecutionTaskBuilder olderSharedBase = branch.Task("Older Shared Base");
                        olderSharedBase.Children(shared =>
                        {
                            ExecutionTaskBuilder install = shared.Task("Install")
                                .After(olderPackage.Id)
                                .Run(() => Task.CompletedTask);

                            shared.Task("Prebuild")
                                .After(install.Id)
                                .Run(() => Task.CompletedTask);
                        });

                        branch.Task("Older Fanout 1").After(olderSharedBase.Id).Run(() => Task.CompletedTask);
                        branch.Task("Older Fanout 2").After(olderSharedBase.Id).Run(() => Task.CompletedTask);
                        branch.Task("Older Fanout 3").After(olderSharedBase.Id).Run(() => Task.CompletedTask);
                    });

                scope.Task("Later Branch")
                    .After(contenderGate.Id)
                    .Children(ExecutionChildMode.Parallel, branch =>
                    {
                        /* Gate this branch so the older contender is already registered as a waiter before the later
                           contender becomes eligible for the same lock. */
                        ExecutionTaskBuilder delay = branch.Task("Delay Later Branch")
                            .Run(async _ => await allowLaterBranch.WaitAsync(seconds: 5));

                        ExecutionTaskBuilder laterSharedBase = branch.Task("Later Shared Base")
                            .After(delay.Id);
                        laterSharedBase.Children(shared =>
                        {
                            ExecutionTaskBuilder install = shared.Task("Install")
                                .Run(() => Task.CompletedTask);

                            shared.Task("Later Build")
                                .After(install.Id)
                                .WithExecutionLocks(sharedLock)
                                .Run(RuntimeTestUtilities.ReportIdUntilReleased(lockWinner, releaseWinner), out laterBuildTaskId);
                        });

                        branch.Task("Later Fanout 1").After(laterSharedBase.Id).Run(() => Task.CompletedTask);
                        branch.Task("Later Fanout 2").After(laterSharedBase.Id).Run(() => Task.CompletedTask);
                        branch.Task("Later Fanout 3").After(laterSharedBase.Id).Run(() => Task.CompletedTask);
                    });
            });
        });

        // Wait for both contenders to be registered as lock waiters, then release the holder and observe the first winner.
        (ExecutionSession session, Task<OperationResult> executeTask) = RuntimeTestUtilities.Start(operation);
        try
        {
            await session.WaitForLockWaitAsync(
                () => olderPackageTaskId,
                seconds: 5,
                "Timed out waiting for the older package-like contender to wait for the shared lock.");

            allowLaterBranch.Set();
            await session.WaitForLockWaitAsync(
                () => laterBuildTaskId,
                seconds: 5,
                "Timed out waiting for the later build-like contender to wait for the shared lock.");

            releaseLockHolder.Set();
            ExecutionTaskId winnerTaskId = await lockWinner.WaitAsync(seconds: 1);

            // The older package-like contender should win because it unlocks the parent-scope fanout that follows prebuild.
            Assert.Equal(olderPackageTaskId, winnerTaskId);
        }
        finally
        {
            allowLaterBranch.Set();
            releaseLockHolder.Set();
            releaseWinner.Set();
            await executeTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    /// <summary>
    /// Confirms that lock priority counts unfinished descendant work inside a downstream parent scope after that scope is
    /// reached, rather than counting only the parent scope node itself.
    /// </summary>
    [Fact]
    public async Task LockReleaseCountsDescendantWorkInsideDownstreamParentScope()
    {
        // Hold the shared lock until both contenders are waiting so release chooses only by downstream-priority scoring.
        ExecutionLock sharedLock = new("downstream-subtree-priority-lock");
        Signal lockHolderStarted = new();
        Signal releaseLockHolder = new();
        Signal allowLaterBranch = new();
        Signal<ExecutionTaskId> lockWinner = new();
        Signal releaseWinner = new();
        ExecutionTaskId olderPackageTaskId = default;
        ExecutionTaskId laterBuildTaskId = default;

        Operation operation = new RuntimeTestUtilities.InlineOperation(root =>
        {
            root.Children(ExecutionChildMode.Parallel, scope =>
            {
                scope.Task("Lock Holder")
                    .WithExecutionLocks(sharedLock)
                    .Run(RuntimeTestUtilities.RunUntilReleased(lockHolderStarted, releaseLockHolder));

                ExecutionTaskBuilder contenderGate = scope.Task("Open Contenders")
                    .Run(async _ => await lockHolderStarted.WaitAsync(seconds: 5));

                scope.Task("Older Branch")
                    .After(contenderGate.Id)
                    .Children(branch =>
                    {
                        ExecutionTaskBuilder olderPackage = branch.Task("Older Package")
                            .WithExecutionLocks(sharedLock)
                            .Run(RuntimeTestUtilities.ReportIdUntilReleased(lockWinner, releaseWinner), out olderPackageTaskId);

                        ExecutionTaskBuilder downstreamParent = branch.Task("Older Downstream Parent")
                            .After(olderPackage.Id);
                        downstreamParent.Children(descendants =>
                        {
                            descendants.Task("Descendant 1").Run(() => Task.CompletedTask);
                        });
                    });

                scope.Task("Later Branch")
                    .After(contenderGate.Id)
                    .Children(branch =>
                    {
                        ExecutionTaskBuilder delay = branch.Task("Delay Later Branch")
                            .Run(async _ => await allowLaterBranch.WaitAsync(seconds: 5));

                        ExecutionTaskBuilder laterBuild = branch.Task("Later Build")
                            .After(delay.Id)
                            .WithExecutionLocks(sharedLock)
                            .Run(RuntimeTestUtilities.ReportIdUntilReleased(lockWinner, releaseWinner), out laterBuildTaskId);

                        laterBuild.Then("Later Follow-up 1").Run(() => Task.CompletedTask)
                            .Then("Later Follow-up 2").Run(() => Task.CompletedTask);
                    });
            });
        });

        (ExecutionSession session, Task<OperationResult> executeTask) = RuntimeTestUtilities.Start(operation);
        ExecutionTaskId winnerTaskId = default;
        try
        {
            await session.WaitForLockWaitAsync(
                () => olderPackageTaskId,
                seconds: 5,
                "Timed out waiting for the older contender to wait for the shared lock.");

            allowLaterBranch.Set();
            await session.WaitForLockWaitAsync(
                () => laterBuildTaskId,
                seconds: 5,
                "Timed out waiting for the later contender to wait for the shared lock.");

            releaseLockHolder.Set();
            winnerTaskId = await lockWinner.WaitAsync(seconds: 1);
        }
        finally
        {
            allowLaterBranch.Set();
            releaseLockHolder.Set();
            releaseWinner.Set();
            await executeTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        // The older contender should win because its downstream parent scope contains more unfinished descendant work.
        Assert.Equal(olderPackageTaskId, winnerTaskId);
    }

    /// <summary>
    /// Confirms that when an earlier same-lock sibling only keeps its own branch alive, a later sibling that completes a
    /// downstream parent scope and unlocks external fanout should still win the lock once both contenders are waiting.
    /// </summary>
    [Fact]
    public async Task LockReleasePrefersSiblingContenderThatUnlocksExternalDownstreamWork()
    {
        // Hold the shared lock until both contenders are waiting so release has to choose directly between FIFO and downstream priority.
        ExecutionLock sharedLock = new("shared-ancestor-sibling-priority-lock");
        Signal lockHolderStarted = new();
        Signal releaseLockHolder = new();
        Signal allowLaterBranch = new();
        Signal<ExecutionTaskId> lockWinner = new();
        Signal releaseWinner = new();
        ExecutionTaskId earlierSiblingTaskId = default;
        ExecutionTaskId downstreamUnlockingSiblingTaskId = default;

        Operation operation = new RuntimeTestUtilities.InlineOperation(root =>
        {
            root.Children(ExecutionChildMode.Parallel, scope =>
            {
                scope.Task("Lock Holder")
                    .WithExecutionLocks(sharedLock)
                    .Run(RuntimeTestUtilities.RunUntilReleased(lockHolderStarted, releaseLockHolder));

                ExecutionTaskBuilder openSiblingContenders = scope.Task("Open Sibling Contenders")
                    .Run(async _ => await lockHolderStarted.WaitAsync(seconds: 5));

                scope.Task("Earlier Branch")
                    .After(openSiblingContenders.Id)
                    .Children(branch =>
                    {
                        ExecutionTaskBuilder earlierDownstreamParent = branch.Task("Earlier Downstream Parent");
                        earlierDownstreamParent.Children(shared =>
                        {
                            // Queue this contender first so a broken tie falls back to FIFO and exposes the shared-ancestor bug.
                            shared.Task("Earlier Sibling Contender")
                                .WithExecutionLocks(sharedLock)
                                .Run(RuntimeTestUtilities.ReportIdUntilReleased(lockWinner, releaseWinner), out earlierSiblingTaskId);
                        });

                        branch.Task("Earlier Fanout")
                            .After(earlierDownstreamParent.Id)
                            .Run(() => Task.CompletedTask);
                    });

                scope.Task("Later Branch")
                    .After(openSiblingContenders.Id)
                    .Children(branch =>
                    {
                        ExecutionTaskBuilder delayLaterBranch = branch.Task("Delay Later Branch")
                            .Run(async _ => await allowLaterBranch.WaitAsync(seconds: 5));

                        ExecutionTaskBuilder laterDownstreamParent = branch.Task("Later Downstream Parent")
                            .After(delayLaterBranch.Id);
                        laterDownstreamParent.Children(shared =>
                        {
                            // This contender completes the later parent scope, which should unlock the later branch fanout.
                            shared.Task("Downstream-Unlocking Sibling Contender")
                                .WithExecutionLocks(sharedLock)
                                .Run(RuntimeTestUtilities.ReportIdUntilReleased(lockWinner, releaseWinner), out downstreamUnlockingSiblingTaskId);
                        });

                        branch.Task("Later Fanout 1")
                            .After(laterDownstreamParent.Id)
                            .Run(() => Task.CompletedTask);

                        branch.Task("Later Fanout 2")
                            .After(laterDownstreamParent.Id)
                            .Run(() => Task.CompletedTask);
                    });
            });
        });

        (ExecutionSession session, Task<OperationResult> executeTask) = RuntimeTestUtilities.Start(operation);
        ExecutionTaskId winnerTaskId = default;
        OperationResult result;
        try
        {
            await session.WaitForLockWaitAsync(
                () => earlierSiblingTaskId,
                seconds: 5,
                "Timed out waiting for the earlier sibling contender to wait for the shared lock.");

            allowLaterBranch.Set();
            await session.WaitForLockWaitAsync(
                () => downstreamUnlockingSiblingTaskId,
                seconds: 5,
                "Timed out waiting for the downstream-unlocking sibling contender to wait for the shared lock.");

            releaseLockHolder.Set();
            winnerTaskId = await lockWinner.WaitAsync(seconds: 1);
        }
        finally
        {
            allowLaterBranch.Set();
            releaseLockHolder.Set();
            releaseWinner.Set();
            result = await executeTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        // The later sibling should win because only it completes the downstream parent scope that opens the external fanout.
        Assert.Equal(downstreamUnlockingSiblingTaskId, winnerTaskId);
        Assert.Equal(ExecutionTaskOutcome.Completed, result.Outcome);
    }
}
