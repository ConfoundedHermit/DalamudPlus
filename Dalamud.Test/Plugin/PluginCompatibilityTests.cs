using System;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;

using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Internal.Loader;

using FFXIVClientStructs.FFXIV.Client.Sound;
using FFXIVClientStructs.FFXIV.Client.System.Threading;

using Lumina.Text.ReadOnly;

using Xunit;

namespace Dalamud.Test.Plugin;

public class PluginCompatibilityTests
{
    [Fact]
    public void ReadOnlyBarWrapperKeepsItsOriginalGetter()
    {
        IDtrBarEntry entry = new LegacyEntry();
        Assert.True(entry.UserHidden);
        Assert.Throws<NotSupportedException>(() => entry.UserHidden = false);
    }

    [Theory]
    [InlineData("FishParameter", "Unknown_70_1", "IntuitionAppear")]
    [InlineData("FishParameter", "Unknown_70_2", "IntuitionFade")]
    [InlineData("FishParameter", "Unknown_70_3", "IntuitionCatch")]
    [InlineData("MainCommand", "Unknown0", "McAggreIndex")]
    public void ExperimentalSheetsExposeBothGetterSignatures(string sheet, string legacy, string current)
    {
        var type = typeof(Lumina.Excel.Sheets.FishParameter).Assembly.GetType($"Lumina.Excel.Sheets.Experimental.{sheet}")!;
        var expected = sheet == "FishParameter" ? typeof(ReadOnlySeString) : typeof(byte);
        Assert.Equal(expected, type.GetMethod($"get_{legacy}")!.ReturnType);
        Assert.Equal(expected, type.GetMethod($"get_{current}")!.ReturnType);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public unsafe void LegacyReadersAllowDiscoveryAndUseHostStorageWhenAvailable(bool largeStringHeap, bool invalidPrivateDependency)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "Reader.dll");
            var old = new PersistedAssemblyBuilder(new AssemblyName("FFXIVClientStructs"), typeof(object).Assembly);
            var oldModule = old.DefineDynamicModule("ClientStructs");
            var plugin = new PersistedAssemblyBuilder(new AssemblyName("Reader"), typeof(object).Assembly);
            var module = plugin.DefineDynamicModule("Reader");
            if (largeStringHeap)
            {
                for (var i = 0; i < 100; i++)
                    module.DefineType(new string('A', 700) + i).CreateType();
            }

            var methods = module.DefineType("Readers", TypeAttributes.Public);
            AddReader(typeof(SoundManager), typeof(nint));
            AddReader(typeof(ThreadManager), typeof(void*));
            methods.CreateType();
            plugin.Save(path);
            var original = File.ReadAllBytes(path);
            if (invalidPrivateDependency)
                File.WriteAllBytes(Path.Combine(dir.FullName, "FFXIVClientStructs.dll"), [1, 2, 3]);

            using var loader = PluginLoader.CreateFromAssemblyFile(path, config =>
            {
                config.IsUnloadable = true;
                config.LoadInMemory = true;
            });
            var loaded = loader.LoadDefaultAssembly();
            var readers = loaded.GetType("Readers")!;
            Assert.Contains(readers, loaded.GetTypes());
            Assert.Equal(original, File.ReadAllBytes(path));
            if (invalidPrivateDependency)
                return;

            var sound = new SoundManager();
            sound.CriticalSection.DebugInfo = 123;
            var thread = new ThreadManager();
            thread.CriticalSection.DebugInfo = 456;
            Assert.Equal((nint)123, readers.GetMethod(nameof(SoundManager))!.Invoke(null, [sound]));
            Assert.Equal((nint)456, readers.GetMethod(nameof(ThreadManager))!.Invoke(null, [thread]));

            void AddReader(Type manager, Type oldFieldType)
            {
                var oldType = oldModule.DefineType(manager.FullName!, TypeAttributes.Public | TypeAttributes.Sealed, typeof(ValueType));
                var field = oldType.DefineField("CriticalSection", oldFieldType, FieldAttributes.Public);
                oldType.CreateType();
                var read = methods.DefineMethod(manager.Name, MethodAttributes.Public | MethodAttributes.Static, typeof(nint), [oldType]);
                var il = read.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, field);
                il.Emit(OpCodes.Conv_I);
                il.Emit(OpCodes.Ret);
            }
        }
        finally
        {
            dir.Delete(true);
        }
    }

    private sealed class LegacyEntry : IDtrBarEntry
    {
        public string Title => "Test";
        public bool HasClickAction => false;
        public SeString? Text { get; set; }
        public SeString? Tooltip { get; set; }
        public bool Shown { get; set; }
        public ushort MinimumWidth { get; set; }
        bool IReadOnlyDtrBarEntry.UserHidden => true;
        public Action<DtrInteractionEvent>? OnClick { get; set; }
        public (Vector2 Min, Vector2 Max) ScreenBounds => default;
        public void Remove() { }
        public void Dispose() { }
    }
}
