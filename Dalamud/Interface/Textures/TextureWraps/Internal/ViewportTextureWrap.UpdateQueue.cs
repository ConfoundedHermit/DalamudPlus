using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Dalamud.Interface.Textures.TextureWraps.Internal;

/// <summary>Owns a texture containing a copy of an ImGui viewport's back buffer.</summary>
internal sealed partial class ViewportTextureWrap
{
    /// <summary>Shares one framework tick across a texture manager's recurring viewport copies.</summary>
    internal sealed class UpdateQueue(TaskFactory ticks, CancellationToken shutdown)
    {
        private readonly Lock gate = new();
        private LinkedList<ViewportTextureWrap>? pending;

        /// <summary>Requests the next copy after a successful or suspended automatic update.</summary>
        /// <param name="wrap">The published capture.</param>
        public void Enqueue(ViewportTextureWrap wrap)
        {
            LinkedList<ViewportTextureWrap> batch;
            lock (this.gate)
            {
                var node = wrap.updateNode!;
                if (wrap.StopRequested || node.List is not null)
                    return;

                if (this.pending is { } pending)
                {
                    pending.AddLast(node);
                    return;
                }

                this.pending = batch = new();
                batch.AddLast(node);
            }

            _ = this.ScheduleAsync(batch);
        }

        /// <summary>Unlinks a stopped capture without canceling the tick for other captures.</summary>
        /// <param name="wrap">The capture to remove.</param>
        public void Remove(ViewportTextureWrap wrap)
        {
            lock (this.gate)
            {
                if (this.pending is { } pending && wrap.updateNode!.List == pending)
                    pending.Remove(wrap.updateNode);
            }
        }

        private async Task ScheduleAsync(LinkedList<ViewportTextureWrap> batch)
        {
            try
            {
                // Post directly to RunOnTick's scheduler with the same isolation. Recurring copies
                // have no time or tick delay to combine into a continuation.
                ticks.CancellationToken.ThrowIfCancellationRequested();
                await ticks.StartNew(() => this.Dispatch(batch), shutdown, TaskCreationOptions.HideScheduler, ticks.Scheduler!)
                           .ConfigureAwait(false);
            }
            catch (Exception error)
            {
                this.Dispatch(batch, error);
            }
        }

        private void Dispatch(LinkedList<ViewportTextureWrap> batch, Exception? error = null)
        {
            lock (this.gate)
            {
                if (this.pending != batch)
                    return;

                // Later arrivals need their own tick. Only this callback now owns the detached list.
                this.pending = null;
            }

            while (batch.First is { } node)
            {
                batch.RemoveFirst();
                if (error is null)
                    node.Value.QueueCopy();
                else if (!node.Value.StopRequested)
                    node.Value.StopUpdates(error);
            }
        }
    }
}
