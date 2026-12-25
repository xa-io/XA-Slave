using System;
using XASlave.Localization;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.Loader;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace XASlave.Services;

[Serializable]
public sealed class SaucyAssistSettings
{
    public bool TargetMachine { get; set; }
    public bool OpenWindow { get; set; }
}

internal sealed class SaucyAssistService : IDisposable
{
    private readonly Configuration config;
    private SaucyAssistSettings Options => config.SaucyAssist;
    private Delegate? owner;
    private Action? open;
    private bool enabled, bound, failed;
    private volatile bool providerChanged;
    private long nextProbe;
    private (bool Target, bool Open) modes;
    private ulong lastTarget;
    private string status = "S75081B593D15CF6E";
    internal UiMessage Status => UiMessage.Key(status);

    internal SaucyAssistService(Configuration configuration)
    {
        config = configuration;
        config.SaucyAssist ??= new();
    }

    internal bool SetEnabled(bool value)
    {
        // XA Mods stores the returned state.
        if (enabled == value) return enabled;
        enabled = value;
        if (value)
        {
            status = "SDB09B7C91D687200";
            providerChanged = true;
            Plugin.PluginInterface.ActivePluginsChanged += OnPluginsChanged;
            Plugin.Framework.Update += Update;
        }
        else
        {
            Plugin.PluginInterface.ActivePluginsChanged -= OnPluginsChanged;
            Plugin.Framework.Update -= Update;
            Release();
            status = "S75081B593D15CF6E";
        }
        return enabled;
    }

    public void Dispose() => SetEnabled(false);

    private void OnPluginsChanged(IActivePluginsChangedEventArgs _) => providerChanged = true;

    private void Update(IFramework _)
    {
        if (!enabled) return;
        try
        {
            var requested = (Target: Options.TargetMachine, Open: Options.OpenWindow);
            var handler = owner;
            if (providerChanged || modes != requested || Environment.TickCount64 >= nextProbe)
            {
                providerChanged = false;
                nextProbe = Environment.TickCount64 + 1000;
                handler = Plugin.CommandManager.Commands.TryGetValue("/saucy", out var command) ? command.Handler : null;
                if (combined != null && ReferenceEquals(handler, combined)) handler = owner;
            }
            if (!ReferenceEquals(owner, handler) || modes != requested)
            {
                Release();
                owner = handler;
                modes = requested;
                status = "SDB09B7C91D687200";
                if (handler == null) return;
                var method = handler.Method;
                // Accept compatible Saucy builds, but never wrap an unrelated command owner.
                if (handler.GetInvocationList().Length != 1 ||
                    method.Module.Assembly.GetName().Name != "Saucy" ||
                    method.DeclaringType?.FullName != "Saucy.Saucy" || method.Name != "OnCommand" ||
                    method.ReturnType != typeof(void) || method.ContainsGenericParameters ||
                    method.GetParameters() is not [var commandParameter, var argumentsParameter] ||
                    commandParameter.ParameterType != typeof(string) || argumentsParameter.ParameterType != typeof(string))
                {
                    status = "S9F9DC6B070615608";
                    return;
                }
                Bind(method);
                bound = true;
                status = "S5FA7AAC5375C5815";
            }
            if (!bound || failed) return;
            if (open == null) return;
            var target = Plugin.TargetManager.Target;
            var id = target?.GameObjectId ?? 0;
            if (lastTarget == id) return;
            lastTarget = id;
            if (target is { IsTargetable: true, BaseId: 2005029 or 197370 }) open();
        }
        catch (Exception ex)
        {
            if (!failed) Plugin.Log.Warning(ex, "[Saucy Assist] Could not bind or use Saucy.");
            Detach();
            failed = true;
            status = "S9F9DC6B070615608";
        }
    }

    private void Bind(MethodInfo command)
    {
        var assembly = command.Module.Assembly;
        if (modes.Open)
        {
            var context = AssemblyLoadContext.GetLoadContext(assembly)!;
            var commons = context.LoadFromAssemblyName(assembly.GetReferencedAssemblies().Single(a => a.Name == "ECommons"));
            var opener = commons.GetType("ECommons.SimpleGui.EzConfigGui", true)!
                .GetMethod("Open", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (opener == null || opener.ReturnType != typeof(void) || opener.ContainsGenericParameters)
                throw new InvalidOperationException("Unsupported Saucy window opener.");
            open = opener.CreateDelegate<Action>();
            lastTarget = Plugin.TargetManager.Target?.GameObjectId ?? 0;
        }
        if (modes.Target) BindCommand();
    }

    private void BeforeCommand(string command, string args)
    {
        if (!bound || !enabled || !string.Equals(command, "/saucy", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(args) || !Plugin.Framework.IsInFrameworkUpdateThread) return;
        try
        {
            if (Plugin.ObjectTable.LocalPlayer is not { } player) return;
            var nearest = Plugin.ObjectTable
                .Where(o => (o.BaseId is 2005029 or 197370) && o.IsTargetable)
                .MinBy(o => Vector3.DistanceSquared(o.Position, player.Position));
            if (nearest != null)
            {
                Plugin.TargetManager.Target = nearest;
                lastTarget = nearest.GameObjectId;
            }
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "[Saucy Assist] Target unavailable."); }
    }

    private void Release()
    {
        Detach();
        owner = null;
        failed = false;
    }

    private void Detach()
    {
        bound = false;
        open = null;
        try
        {
            if (handlerField != null && ReferenceEquals(handlerField.GetValue(commandInfo), combined))
                handlerField.SetValue(commandInfo, owner);
        }
        catch (Exception ex) { Plugin.Log.Warning(ex, "[Saucy Assist] Command restore failed."); }
        handlerField = null;
        commandInfo = combined = null;
    }

    private object? commandInfo;
    private FieldInfo? handlerField;
    private Delegate? combined;

    // Keep the registration and original command intact. Prepend only while the verified handler owns it.
    private void BindCommand()
    {
        var info = Plugin.CommandManager.Commands["/saucy"];
        if (!ReferenceEquals(info.Handler, owner) || owner!.GetInvocationList().Length != 1)
            throw new InvalidOperationException("Saucy command owner changed.");
        var field = info.GetType().GetField("<Handler>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        if (field == null || field.FieldType != owner.GetType())
            throw new InvalidOperationException("Unsupported command handler layout.");
        var before = Delegate.CreateDelegate(owner.GetType(), this, nameof(BeforeCommand));
        commandInfo = info;
        handlerField = field;
        combined = Delegate.Combine(before, owner);
        field.SetValue(info, combined);
        if (!ReferenceEquals(info.Handler, combined))
            throw new InvalidOperationException("Command binding rejected.");
    }
}
