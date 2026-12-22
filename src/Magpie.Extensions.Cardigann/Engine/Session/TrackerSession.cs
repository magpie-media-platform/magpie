using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;

namespace Magpie.Extensions.Cardigann.Engine.Session;

internal sealed class TrackerSession
{
    private readonly Lock _replaceGate = new();
    private int _authenticated;
    private string? _clearanceUserAgent;
    private int _clearanceStamp;
    private int _generation;
    private long _tlsBindingExpiry;

    public bool Authenticated
    {
        get => Volatile.Read(ref _authenticated) != 0;
        set => Volatile.Write(ref _authenticated, value ? 1 : 0);
    }

    public string? ClearanceUserAgent
    {
        get => Volatile.Read(ref _clearanceUserAgent);
        set => Volatile.Write(ref _clearanceUserAgent, value);
    }

    public int ClearanceStamp
    {
        get => Volatile.Read(ref _clearanceStamp);
        set => Volatile.Write(ref _clearanceStamp, value);
    }

    public int Generation => Volatile.Read(ref _generation);

    public CookieContainer Cookies { get; set; } = new();

    public Dictionary<string, (CardigannLoginOutcome Outcome, DateTimeOffset RetryAt)> RejectedLogins { get; } = [];

    public SolverQueue ClearanceGate { get; } = new() { WaitForBackground = true };

    public bool ClearanceIsTlsBound(DateTimeOffset now) => now.UtcTicks < Volatile.Read(ref _tlsBindingExpiry);

    public void BindClearanceToTls(DateTimeOffset expiry) =>
        Volatile.Write(ref _tlsBindingExpiry, expiry.UtcTicks);

    public void ClearTlsBinding() => Volatile.Write(ref _tlsBindingExpiry, 0);

    public void Replace(int generation)
    {
        lock (_replaceGate)
        {
            if (Generation != generation)
            {
                return;
            }

            Authenticated = false;
            ClearanceUserAgent = null;
            Cookies = new CookieContainer();
            ClearTlsBinding();

            Volatile.Write(ref _generation, generation + 1);
        }
    }
}
