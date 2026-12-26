using System.ComponentModel;

// The old pointer fields overlap the first word of the inline critical sections.
// "Section" is a suffix of "CriticalSection" so the plugin loader can redirect
// just a legacy reference without changing the shared string or any type layout.
namespace FFXIVClientStructs.FFXIV.Client.Sound
{
    public unsafe partial struct SoundManager
    {
        [FieldOffset(0x328), EditorBrowsable(EditorBrowsableState.Never), Obsolete("Use CriticalSection.")]
        public nint Section;
    }
}

namespace FFXIVClientStructs.FFXIV.Client.System.Threading
{
    public unsafe partial struct ThreadManager
    {
        [FieldOffset(0x10), EditorBrowsable(EditorBrowsableState.Never), Obsolete("Use CriticalSection.")]
        public void* Section;
    }
}
