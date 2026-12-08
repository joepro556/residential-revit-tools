// =============================================================================
// CTR.Core — Logger Abstraction
// =============================================================================
// Replaces pyRevit's `script.get_logger()` with a thin abstraction. Tools
// receive an ICtrLogger via constructor injection; the host (e.g. the
// LogicGraph WebView2 add-in) supplies a concrete implementation that routes
// to wherever it likes (TaskDialog, OutputView, file).
// =============================================================================

using System;

namespace CTR.Core.Common;

public enum LogLevel
{
    Debug,
    Info,
    Warn,
    Error
}

public interface ICtrLogger
{
    void Log(LogLevel level, string message, Exception? ex = null);
}

public static class CtrLoggerExtensions
{
    public static void Debug(this ICtrLogger l, string m) => l.Log(LogLevel.Debug, m);
    public static void Info (this ICtrLogger l, string m) => l.Log(LogLevel.Info,  m);
    public static void Warn (this ICtrLogger l, string m) => l.Log(LogLevel.Warn,  m);
    public static void Error(this ICtrLogger l, string m, Exception? ex = null)
        => l.Log(LogLevel.Error, m, ex);
}

/// <summary>Default null-object logger — used when no host logger is wired up.</summary>
public sealed class NullLogger : ICtrLogger
{
    public static readonly NullLogger Instance = new();
    public void Log(LogLevel level, string message, Exception? ex = null) { }
}
