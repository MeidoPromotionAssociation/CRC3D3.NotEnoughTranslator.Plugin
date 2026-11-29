using System;

namespace System.Runtime.CompilerServices;

/// <summary>
/// 为 .NET Framework 提供编译器识别插值字符串处理器所需的属性。
/// Supplies the compiler marker for interpolated string handlers on .NET Framework.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
internal sealed class InterpolatedStringHandlerAttribute : Attribute;

/// <summary>
/// 指定传给插值字符串处理器的日志方法参数。
/// Identifies the logging method argument passed to the interpolated string handler.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter)]
internal sealed class InterpolatedStringHandlerArgumentAttribute : Attribute
{
    /// <summary>
    /// 保存要转发的参数名。
    /// Store the name of the argument to forward.
    /// </summary>
    public InterpolatedStringHandlerArgumentAttribute(string argument)
    {
        Arguments = new[] { argument };
    }

    public string[] Arguments { get; }
}
