using System.Globalization;
using System.Reflection;

namespace Dinext.Project.DesktopProbe;

internal static class ProjectDispatch
{
    // Some Project installations expose IDispatch without the type information required by dynamic.
    public static object Get(object target, string name, params object[] arguments) =>
        GetNullable(target, name, arguments)
        ?? throw new InvalidOperationException($"Project did not return {name}.");

    public static object? GetNullable(object target, string name, params object[] arguments) =>
        target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, arguments);

    public static void Set(object target, string name, object value) =>
        target.GetType().InvokeMember(name, BindingFlags.SetProperty, null, target, [value]);

    public static object? Call(object target, string name, params object[] arguments) =>
        CallNamed(target, name, arguments, null);

    public static object? CallNamed(object target, string name, object[] arguments, string[]? argumentNames) =>
        target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, arguments, null,
            CultureInfo.CurrentCulture, argumentNames);
}
