using Npgsql;

namespace Hookline.Core;

/// <summary>The settings of the section <c>Hookline</c> (environment: <c>Hookline__Name</c>).</summary>
public sealed class HooklineOptions
{
    public const string Section = "Hookline";

    public string ConnectionString { get; set; } = "";

    /// <summary>Base64 of 32 bytes. It encrypts the endpoint secrets in the database.</summary>
    public string MasterKey { get; set; } = "";

    /// <summary>The key that creates tenants. Empty: the admin API is off.</summary>
    public string AdminKey { get; set; } = "";

    public bool RequireHttps { get; set; } = true;

    /// <summary>Host names that can resolve to a private address. For local receivers only.</summary>
    public string[] AllowedPrivateHosts { get; set; } = [];

    /// <summary>The most deliveries that one worker sends at the same time. One tenant can use half of them.</summary>
    public int MaxParallel { get; set; } = 200;

    public int DefaultMaxConcurrency { get; set; } = 20;
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(200);
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>After this time, another worker can take the delivery of a worker that crashed.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(30);

    public int MaxAttempts { get; set; } = 8;
    public TimeSpan BackoffBase { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan BackoffMax { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The failures in a row that open the circuit of an endpoint.</summary>
    public int CircuitThreshold { get; set; } = 5;
    public TimeSpan CircuitCooldown { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Events older than this are deleted, if no enabled endpoint waits for them.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// The default of Npgsql is 100 connections for each program, and the default of PostgreSQL is 100 for all of them.
    /// So a program gets 30, if the connection string does not have its own limit.
    /// </summary>
    internal string LimitedConnectionString()
    {
        var builder = new NpgsqlConnectionStringBuilder(ConnectionString);
        if (!builder.Keys.Cast<string>().Contains("Maximum Pool Size")) builder.MaxPoolSize = 30;
        return builder.ConnectionString;
    }

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString)) return "Hookline:ConnectionString is not set.";
        var key = new byte[33];
        if (!Convert.TryFromBase64String(MasterKey, key, out var length) || length != 32)
            return "Hookline:MasterKey must be base64 of 32 bytes. Make one with: openssl rand -base64 32";
        if (RequestTimeout <= TimeSpan.Zero || CircuitCooldown <= TimeSpan.Zero || Retention <= TimeSpan.Zero)
            return "Hookline: RequestTimeout, CircuitCooldown and Retention must be positive.";
        // A short lease lets a second worker send a delivery that the first worker still sends.
        if (Lease < RequestTimeout * 2) return "Hookline:Lease must be at least two times Hookline:RequestTimeout.";
        if (MaxParallel < 1 || MaxAttempts < 1 || CircuitThreshold < 1 || DefaultMaxConcurrency is < 1 or > 1000)
            return "Hookline: MaxParallel, MaxAttempts, CircuitThreshold and DefaultMaxConcurrency must be 1 or more.";
        if (PollInterval <= TimeSpan.Zero || BackoffBase <= TimeSpan.Zero || BackoffMax < BackoffBase)
            return "Hookline: PollInterval and BackoffBase must be positive, and BackoffMax at least BackoffBase.";
        return null;
    }
}
