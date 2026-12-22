using System.Threading;
using System.Threading.Tasks;

namespace Dalamud.Interface.Textures.TextureWraps.Internal;

/// <inheritdoc cref="IDrawListTextureWrap"/>
internal sealed unsafe partial class DrawListTextureWrap
{
    /// <summary>
    /// Pins a target or renderer until its last draw has restored state and left the device guard.
    /// Shutdown can start inside a draw, so the last user performs deferred cleanup without a blocking wait.
    /// </summary>
    private sealed class DrawLifetime(Action release)
    {
        private readonly Lock gate = new();
        private TaskCompletionSource? stopped;
        private int active;

        public Scope Enter()
        {
            lock (this.gate)
            {
                if (this.stopped is not null)
                    return default;

                this.active++;
                return new(this);
            }
        }

        public Task Stop()
        {
            lock (this.gate)
            {
                if (this.stopped is not null)
                    return this.stopped.Task;

                this.stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (this.active != 0)
                    return this.stopped.Task;
            }

            this.Release();
            return this.stopped.Task;
        }

        private void Exit()
        {
            lock (this.gate)
            {
                if (--this.active != 0 || this.stopped is null)
                    return;
            }

            this.Release();
        }

        private void Release()
        {
            release();
            this.stopped!.SetResult();
        }

        public readonly ref struct Scope(DrawLifetime owner)
        {
            public bool Admitted => owner is not null;

            public void Dispose() => owner?.Exit();
        }
    }
}
