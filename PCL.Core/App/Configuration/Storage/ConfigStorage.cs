using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using PCL.Core.App.IoC;
using PCL.Core.App.Localization;
using PCL.Core.Logging;
using PCL.Core.Utils.Diagnostics;
using PCL.Core.Utils;

namespace PCL.Core.App.Configuration.Storage;

public enum StorageAction
{
    Get,
    Exists,
    Set,
    Delete
}

/// <summary>
/// 存取仓库模型实现与底层抽象。
/// </summary>
public abstract class ConfigStorage : IConfigProvider
{
    protected abstract bool OnAccess<TKey, TValue>(
        StorageAction action,
        ref TKey key,
        [NotNullWhen(true)] ref TValue value,
        object? argument);

    protected virtual void OnStop() { }

    /// <summary>
    /// 停止存取工作，保存并释放资源。
    /// </summary>
    public void Stop() => OnStop();

#if DEBUG
    private static readonly bool _EnableTrace = Environment.GetCommandLineArgs().Skip(1).Contains("--trace-traffic");
#endif

    /// <summary>
    /// 执行存取操作。
    /// </summary>
    /// <param name="action">操作类型</param>
    /// <param name="key">键</param>
    /// <param name="value">值，若无值则为该类型默认值</param>
    /// <param name="argument">上下文参数</param>
    /// <typeparam name="TKey">键的类型</typeparam>
    /// <typeparam name="TValue">值的类型</typeparam>
    /// <returns>是否有输出值</returns>
    public bool Access<TKey, TValue>(
        StorageAction action,
        ref TKey key,
        [NotNullWhen(true)] ref TValue value,
        object? argument)
    {
        const string logModule = "Config";
        var hasOutput = false;
        try
        {
            hasOutput = OnAccess(action, ref key, ref value, argument);
        }
        catch (Exception ex)
        {
            // 配置值和上下文可能包含凭据，失败时也不能依赖再次序列化这些对象。
            LogWrapper.Fatal(ex, logModule, Lang.Text("Config.Error.AccessFailed.Message", action));
            Lifecycle.ForceShutdown(-2);
        }
#if DEBUG
        if (_EnableTrace)
        {
            LogWrapper.Trace(logModule, _GenerateDiagnosticsInfo(action, key, value, hasOutput, argument));
        }
#endif
        return hasOutput;
    }

    private static readonly JsonSerializerOptions _SerializerOptions = new(JsonCompat.SerializerOptions)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private string _GenerateDiagnosticsInfo<TKey, TValue>(
        StorageAction accessAction,
        TKey? accessKey,
        TValue? accessValue,
        bool accessHasValue,
        object? accessContext)
    {
        var context = JsonSerializer.Serialize(accessContext, _SerializerOptions);
        var key = JsonSerializer.Serialize(accessKey, _SerializerOptions);
        var value = JsonSerializer.Serialize(accessValue, _SerializerOptions);
        var caller = "Caller: " + StackHelper.GetDirectCallerName(includeParameters: true, skipAppFrames: 2);
        var msg = $"Storage Access: {accessAction} {ToString()}\n" +
            $"|- Context: {(accessContext is null ? "" : "(" + accessContext.GetType().Name + ") ")}{context}\n" +
            $"|- Key: ({typeof(TKey).Name}) {key}\n" +
            $"|- Value: ({typeof(TValue).Name}) {(accessHasValue ? value : "undefined")}\n" +
            $"|- {caller}";
        return msg;
    }

    public bool GetValue<T>(string key, [NotNullWhen(true)] out T? value, object? argument = null)
    {
        var keyRef = key;
        T? valueRef = default;
        var hasValue = Access(StorageAction.Get, ref keyRef, ref valueRef, argument);
        value = valueRef;
        return hasValue;
    }

    public void SetValue<T>(string key, T value, object? argument = null)
    {
        var keyRef = key;
        var valueRef = value;
        Access(StorageAction.Set, ref keyRef, ref valueRef, argument);
    }

    public void Delete(string key, object? argument = null)
    {
        var keyRef = key;
        object? valueRef = null;
        Access(StorageAction.Delete, ref keyRef, ref valueRef, argument);
    }

    public bool Exists(string key, object? argument = null)
    {
        var keyRef = key;
        var resultRef = false;
        return Access(StorageAction.Exists, ref keyRef, ref resultRef, argument) && resultRef;
    }

    public override string ToString() => $"{GetType().Name}@{GetHashCode()}";
}
