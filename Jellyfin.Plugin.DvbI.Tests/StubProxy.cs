using System;
using System.Reflection;

namespace Jellyfin.Plugin.DvbI.Tests;

/// <summary>
/// Implements a Jellyfin interface with a function per call, for the few members a test needs.
/// </summary>
public class StubProxy : DispatchProxy
{
    private Func<MethodInfo, object?[], object?> _invoke = static (_, _) => null;

    public static T Create<T>(Func<MethodInfo, object?[], object?> invoke)
        where T : class
    {
        var proxy = DispatchProxy.Create<T, StubProxy>();
        ((StubProxy)(object)proxy)._invoke = invoke;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _invoke(targetMethod!, args ?? []);
}
