using System;
using System.Reflection;
using System.Threading.Tasks;

namespace Dalamud.Test.Interface;

/// <summary>
/// Temporarily replaces a scene dependency on the serialized WARP fixture's owner thread.
/// </summary>
internal sealed class SceneService<T> : IDisposable where T : IServiceType
{
    private static readonly FieldInfo Source = typeof(Service<T>).GetField("instanceTcs", BindingFlags.NonPublic | BindingFlags.Static)!;
    private readonly object previous = Source.GetValue(null)!;

    public SceneService() => Source.SetValue(null, new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously));

    public SceneService(T value)
    {
        var supplied = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        supplied.SetResult(value);
        Source.SetValue(null, supplied);
    }

    public void Dispose() => Source.SetValue(null, this.previous);
}
