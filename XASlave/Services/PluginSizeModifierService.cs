using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiBackend.Delegates;
using XASlave.Localization;

namespace XASlave.Services;

internal sealed class PluginSizeModifierService(Configuration config) : IDisposable
{
    internal const int Minimum = 50, Maximum = 300;
    private readonly object gate = new();
    private delegate ref ImGuiBuildUiDelegate? DrawSlot(object manager);
    private DrawSlot? slot;
    private object? manager;
    private FieldInfo? owner;
    private PropertyInfo? internalName;
    private WeakReference<ImGuiBuildUiDelegate>? observed;
    private bool disposed;
    private bool unavailable;
    private volatile bool active;
    private readonly HashSet<string> attached = new(StringComparer.OrdinalIgnoreCase);

    private float? outerScale;
    internal float DefaultScale => outerScale ?? ImGui.GetIO().FontGlobalScale;

    internal UiMessage Status => UiMessage.Key(unavailable ? "SCA184496974204A0" :
        active ? "S92C1CDFDF4CB9CF6" : "S75081B593D15CF6E");

    internal bool IsAttached(string name) { lock (gate) return attached.Contains(name); }

    // Keep the host's OnDraw delegate intact so its normal -= on unload still works.
    // UiBuilder catches peer draw exceptions before returning to the outer draw list.
    private sealed class Scope(PluginSizeModifierService service, int percent)
    {
        internal readonly PluginSizeModifierService Service = service;
        private float previous;
        private bool entered;

        internal void Enter()
        {
            if (!Service.active) return;
            var io = ImGui.GetIO();
            previous = io.FontGlobalScale;
            Service.outerScale = previous;
            entered = true;
            io.FontGlobalScale = percent / 100f;
        }

        internal void Exit()
        {
            if (!entered) return;
            var io = ImGui.GetIO();
            io.FontGlobalScale = previous;
            Service.outerScale = null;
            entered = false;
        }
    }

    private void Bind()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var builder = typeof(UiBuilder);
        manager = builder.GetField("interfaceManager", flags)?.GetValue(Plugin.PluginInterface.UiBuilder)
            ?? throw new MissingFieldException();
        owner = builder.GetField("plugin", flags) ?? throw new MissingFieldException();
        internalName = owner.FieldType.GetProperty("InternalName") ?? throw new MissingMemberException();
        var field = manager.GetType().GetField("Draw", flags);
        if (field == null || field.FieldType != typeof(ImGuiBuildUiDelegate) || field.IsInitOnly ||
            internalName.PropertyType != typeof(string) || builder.GetMethod("OnDraw", flags) == null)
            throw new MissingMemberException();

        // A field reference lets us compare/exchange against concurrent plugin loads.
        var method = new DynamicMethod("GetDrawSlot", field.FieldType.MakeByRefType(),
            [typeof(object)], typeof(PluginSizeModifierService), true);
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, manager.GetType());
        il.Emit(OpCodes.Ldflda, field);
        il.Emit(OpCodes.Ret);
        var access = method.CreateDelegate<DrawSlot>();
        var callbacks = access(manager);
        // Refuse unknown host layouts before editing any subscriptions.
        foreach (var callback in Delegate.EnumerateInvocationList(callbacks))
        {
            if (ReferenceEquals(callback.Target, Plugin.PluginInterface.UiBuilder) && callback.Method.Name == "OnDraw" &&
                internalName.GetValue(owner.GetValue(callback.Target)) is string id &&
                string.Equals(id, Plugin.PluginInterface.InternalName, StringComparison.Ordinal))
            {
                slot = access;
                return;
            }
        }
        throw new MissingMemberException();
    }

    internal bool SetEnabled(bool enable)
    {
        lock (gate)
        {
            if (disposed) return false;
            active = enable;
            unavailable = false;
            Refresh(true);
            return active;
        }
    }

    internal void Refresh(bool force = false)
    {
        if (!force && !active) return;
        lock (gate)
        {
            if (disposed) return;
            try
            {
                if (slot == null && active) Bind();
                if (slot != null && (attached.Count != 0 || (active && config.PluginZoomPercent.Count != 0)))
                    Reconcile(force);
            }
            catch (Exception error)
            {
                active = false;
                unavailable = true;
                Plugin.Log.Warning(error, "Plugin Size Modifyer disabled because the Dalamud draw contract is unavailable.");
                try { if (slot != null) Reconcile(true); }
                catch (Exception cleanup) { Plugin.Log.Warning(cleanup, "Could not detach inactive plugin scale callbacks."); }
            }
        }
    }

    private void Reconcile(bool force)
    {
        ref var draw = ref slot!(manager!);
        while (true)
        {
            var current = Volatile.Read(ref draw);
            if (!force && observed != null && observed.TryGetTarget(out var last) && ReferenceEquals(current, last))
                return;

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var removed = false;
            ImGuiBuildUiDelegate? next = null;
            foreach (var callback in Delegate.EnumerateInvocationList(current))
            {
                if (callback.Target is Scope marker && ReferenceEquals(marker.Service, this))
                {
                    removed = true;
                    continue;
                }
                if (active && callback.Target is UiBuilder builder && callback.Method.Name == "OnDraw" &&
                    internalName!.GetValue(owner!.GetValue(builder)) is string id &&
                    config.PluginZoomPercent.TryGetValue(id, out var zoom))
                {
                    var scope = new Scope(this, Math.Clamp(zoom, Minimum, Maximum));
                    next += scope.Enter;
                    next += callback;
                    next += scope.Exit;
                    names.Add(id);
                }
                else next += callback;
            }

            if (!removed && names.Count == 0) next = current;
            else if (!ReferenceEquals(Interlocked.CompareExchange(ref draw, next, current), current)) continue;
            attached.Clear();
            attached.UnionWith(names);
            observed = next == null ? null : new(next);
            return;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            active = false;
            if (slot != null) Reconcile(true);
            disposed = true;
        }
    }
}
