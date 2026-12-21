using System;
using System.Threading;
using System.Threading.Tasks;

using Xunit;

namespace Dalamud.Test.Interface;

/// <summary>Lets installer tests run the work and release its completion separately.</summary>
internal sealed class InstallerWorker
{
    private TaskCompletionSource? gate;
    private Action? action;

    public int Submissions { get; private set; }

    public int Builds { get; private set; }

    public int ThreadId { get; private set; }

    public Task Run(Action build)
    {
        Assert.Null(this.gate);
        this.Submissions++;
        this.action = build;
        this.gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return this.gate.Task;
    }

    public void Build()
    {
        var build = this.action!;
        this.action = null;
        var work = Task.Factory.StartNew(
            () =>
            {
                this.ThreadId = Environment.CurrentManagedThreadId;
                this.Builds++;
                build();
            },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        work.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }

    public void Complete(Task pending, bool fail = false)
    {
        var current = this.gate!;
        if (fail)
            current.SetException(new InvalidOperationException("Injected build failure"));
        else
        {
            if (this.action != null)
                this.Build();
            current.SetResult();
        }

        this.gate = null;
        pending.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }
}
