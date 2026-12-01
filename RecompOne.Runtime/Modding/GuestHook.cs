using RecompOne.Runtime.Context;
using RecompOne.Runtime.Memory;

namespace RecompOne.Runtime.Modding;

/// <summary>
/// Gate object behind a recompiled function's <c>__hook_&lt;name&gt;</c> field
/// (pipeline 11, CrashBandicoot.Launcher HookGatePass). The generated function
/// starts with <c>if (__hook_F != null &amp;&amp; __hook_F.Enter(c, m)) return;</c>.
/// Enter runs the mod hooks; their "orig" re-enters the same function with a
/// one-shot bypass, so the body runs once. Guest code is single-threaded.
/// </summary>
public sealed class GuestHook
{
    readonly HookManager.FunctionHooks _hooks;
    readonly Action<CpuContext, IMemory> _target;
    readonly Action<CpuContext, IMemory> _callOriginal;
    bool _bypass;

    internal GuestHook(HookManager.FunctionHooks hooks, Action<CpuContext, IMemory> target)
    {
        _hooks = hooks;
        _target = target;
        _callOriginal = CallOriginal;
    }

    /// <summary>True when the hooks handled the call (the generated body must return).</summary>
    public bool Enter(CpuContext c, IMemory m)
    {
        if (_bypass)
        {
            _bypass = false;
            return false;
        }
        HookManager.Invoke(_hooks, _callOriginal, c, m);
        return true;
    }

    void CallOriginal(CpuContext c, IMemory m)
    {
        _bypass = true;
        _target(c, m);
    }
}
