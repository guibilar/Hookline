using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Dapper;
using Hookline.Core.Security;
using Npgsql;

namespace Hookline.LoadTest;

/// <summary>
/// The local proof: it starts a real API process and real worker processes, sends events, kills workers, and compares
/// the events that the API accepted with the events that arrived.
/// </summary>
public static class LoadTestProgram
{
    private const string AdminKey = "load-test";
    private static readonly string MasterKey = Convert.ToBase64String(new byte[32]);

    public static async Task<int> Main(string[] args)
    {
        var config = new ConfigurationBuilder().AddCommandLine(args).Build();
        var rate = config.GetValue("rate", 500);
        var seconds = config.GetValue("seconds", 20);
        var workers = config.GetValue("workers", 2);
        var server = config["db"] ?? Environment.GetEnvironmentVariable("HOOKLINE_TEST_DB")
            ?? "Host=127.0.0.1;Port=5440;Username=hookline;Password=hookline;Database=postgres";

        var report = new StringBuilder();
        void Line(string text = "")
        {
            Console.WriteLine(text);
            report.AppendLine(text);
        }

        Line("# Load test report");
        Line();
        Line(string.Create(CultureInfo.InvariantCulture, $"{DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC, {Environment.ProcessorCount} CPU cores, {workers} worker processes, {seconds} seconds for each scenario."));
        Line("The API, the workers, PostgreSQL, the sender and the receiver share this one machine.");
        Line();
        Line("| Scenario | Accepted | Arrived | Lost | Duplicates | Bad signatures | Refused by API | Kills | Recovered | p50 ms | p95 ms | p99 ms |");
        Line("|---|---|---|---|---|---|---|---|---|---|---|---|");

        var ok = true;
        async Task<Result> RunAsync(string name, Scenario scenario)
        {
            var r = await RunScenarioAsync(server, scenario);
            Line(string.Create(CultureInfo.InvariantCulture, $"| {name} | {r.Accepted} | {r.Arrived} | {r.Lost} | {r.Duplicates} | {r.BadSignatures} | {r.Refused} | {r.Kills} | {r.Recovered} | {r.P50:F0} | {r.P95:F0} | {r.P99:F0} |"));
            // A refused event is not lost, but it means that the API did not keep the rate.
            ok &= r is { Lost: 0, BadSignatures: 0, Refused: 0, Accepted: > 0 };
            // Without a recovered delivery, the kills did not hit an open request and the scenario proves nothing.
            if (scenario.KillEvery is not null) ok &= r.Recovered > 0;
            return r;
        }

        var steady = new Scenario(rate, seconds, workers);
        await RunAsync($"Steady, {rate}/s", steady);
        await RunAsync($"All workers killed every 4 s, 2% errors, {rate}/s", steady with { KillEvery = TimeSpan.FromSeconds(4), FailureRate = 0.02, ReceiverDelay = 100 });
        var small = steady with { Rate = Math.Max(1, rate / 5) };
        var alone = await RunAsync($"Healthy endpoints alone, {small.Rate}/s", small);
        var beside = await RunAsync($"Healthy endpoints beside one that times out, {small.Rate}/s", small with { SlowRate = small.Rate });

        Line();
        Line("The times are from the intake of the event to the start of the first attempt. They are only for the healthy endpoints.");
        Line("Recovered: deliveries that a killed worker held. A new worker sent them after the lease of 8 seconds. They set the p99 of that scenario.");
        Line("A duplicate is correct after a kill: delivery is at least once, and receivers remove duplicates by the event ID.");
        Line();
        // The isolation target: p95 beside the slow endpoint is at most 100 ms more.
        var isolated = beside.P95 <= alone.P95 + 100;
        ok &= isolated;
        Line(string.Create(CultureInfo.InvariantCulture, $"Isolation: p95 changed from {alone.P95:F0} ms to {beside.P95:F0} ms (limit: +100 ms): {(isolated ? "pass" : "FAIL")}."));
        Line($"Result: {(ok ? "PASS" : "FAIL")}");
        if (config["output"] is { } output) await File.WriteAllTextAsync(output, report.ToString());
        return ok ? 0 : 1;
    }

    private sealed record Scenario(int Rate, int Seconds, int Workers)
    {
        public TimeSpan? KillEvery { get; init; }
        public double FailureRate { get; init; }
        /// <summary>Milliseconds before the receiver answers. It keeps requests open, so that a kill hits some of them.</summary>
        public int ReceiverDelay { get; init; }
        /// <summary>Events per second for an extra endpoint that never answers.</summary>
        public int SlowRate { get; init; }
    }

    private sealed record Result(int Accepted, int Arrived, int Lost, int Duplicates, int BadSignatures, int Refused, int Kills, int Recovered,
        double P50, double P95, double P99);

    private static async Task<Result> RunScenarioAsync(string server, Scenario scenario)
    {
        var database = "hookline_load_" + Guid.NewGuid().ToString("N");
        var connection = new NpgsqlConnectionStringBuilder(server) { Database = database, MaxPoolSize = 25 }.ConnectionString;
        await using (var c = new NpgsqlConnection(server)) await c.ExecuteAsync($"create database {database}");

        var processes = new List<Process>();
        await using var receiver = await Receiver.StartAsync(scenario);
        try
        {
            var apiUrl = $"http://127.0.0.1:{FreePort()}";
            processes.Add(StartProcess("Hookline.Api", connection, apiUrl));
            using var client = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 100 }) { BaseAddress = new Uri(apiUrl) };
            await WaitUntilAsync(async () => (await client.GetAsync("/health")).IsSuccessStatusCode, TimeSpan.FromSeconds(30), "The API did not start.");

            await SetUpAsync(client, receiver, scenario.SlowRate > 0);
            var slots = new Process[scenario.Workers];
            for (var i = 0; i < slots.Length; i++) processes.Add(slots[i] = StartProcess("Hookline.Worker", connection, null));
            // The start of a process is not part of the measurement. This event proves that the workers are ready.
            await PostAsync(client, "warmup", 0);
            await WaitUntilAsync(() => Task.FromResult(receiver.WarmUps > 0), TimeSpan.FromSeconds(30), "The workers did not start.");
            await Task.Delay(1000);

            var accepted = new ConcurrentBag<string>();
            var refused = 0;
            var kills = 0;
            using var sending = new CancellationTokenSource();
            var killer = KillAsync();
            var slow = SendAsync("slow", scenario.SlowRate, id => { });
            await SendAsync("load", scenario.Rate, accepted.Add);
            await slow;
            await sending.CancelAsync();
            await killer;

            // An event counts as lost if it did not arrive two minutes after the end. The queue must be empty too:
            // a killed worker can leave a delivery that arrived, but whose lease must still expire.
            await using var db = new NpgsqlConnection(connection);
            var deadline = DateTime.UtcNow.AddMinutes(2);
            while (DateTime.UtcNow < deadline)
            {
                var pending = await db.ExecuteScalarAsync<bool>("""
                    select exists (select 1 from deliveries d join events e on e.id = d.event_id
                                   where d.status = 'pending' and e.type like 'load%')
                    """);
                if (!pending) break;
                await Task.Delay(100);
            }

            var p = (await db.QuerySingleAsync<(double, double, double, int)>("""
                select percentile_cont(0.5) within group (order by ms), percentile_cont(0.95) within group (order by ms),
                       percentile_cont(0.99) within group (order by ms),
                       (select count(*) from deliveries where expired_leases > 0)::int
                from (select extract(epoch from min(a.started_at) - e.created_at)::float8 * 1000 as ms
                      from events e join deliveries d on d.event_id = e.id join delivery_attempts a on a.delivery_id = d.id
                      where e.type like 'load%' group by e.id) x
                """, commandTimeout: 60));
            var arrived = accepted.Count(receiver.Counts.ContainsKey);
            return new Result(accepted.Count, arrived, accepted.Count - arrived, receiver.Counts.Values.Sum() - receiver.Counts.Count,
                receiver.BadSignatures, refused, kills, p.Item4, p.Item1, p.Item2, p.Item3);

            // An open loop: a slow API does not lower the rate.
            async Task SendAsync(string kind, int rate, Action<string> onAccepted)
            {
                var clock = Stopwatch.StartNew();
                var requests = new List<Task>();
                var total = rate * scenario.Seconds;
                for (var sent = 0; sent < total;)
                {
                    for (var due = Math.Min(total, (int)(clock.Elapsed.TotalSeconds * rate) + 1); sent < due; sent++)
                    {
                        var number = sent;
                        requests.Add(Task.Run(async () =>
                        {
                            if (await PostAsync(client, kind == "load" ? $"load.{number % Endpoints}" : kind, number) is { } id) onAccepted(id);
                            else Interlocked.Increment(ref refused);
                        }));
                    }
                    await Task.Delay(5);
                }
                await Task.WhenAll(requests);
            }

            async Task KillAsync()
            {
                if (scenario.KillEvery is not { } every) return;
                try
                {
                    while (true)
                    {
                        await Task.Delay(every, sending.Token);
                        // All at once is the worst case: no other worker can help until a new one starts.
                        foreach (var worker in slots) worker.Kill(); // SIGKILL: no cleanup code runs.
                        kills += slots.Length;
                        for (var i = 0; i < slots.Length; i++)
                        {
                            await slots[i].WaitForExitAsync();
                            processes.Add(slots[i] = StartProcess("Hookline.Worker", connection, null));
                        }
                    }
                }
                catch (OperationCanceledException) { }
            }
        }
        finally
        {
            foreach (var process in processes)
            {
                if (!process.HasExited) process.Kill();
                process.Dispose();
            }
            await using var c = new NpgsqlConnection(server);
            await c.ExecuteAsync($"drop database {database} with (force)");
        }
    }

    private const int Endpoints = 5;

    private static async Task SetUpAsync(HttpClient client, Receiver receiver, bool withSlow)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/tenants") { Content = JsonContent.Create(new { name = "load" }) };
        request.Headers.Add("X-Admin-Key", AdminKey);
        using var response = (await client.SendAsync(request)).EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new("Bearer",
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("apiKey").GetString());

        for (var i = 0; i < Endpoints; i++)
        {
            // Endpoint 0 also gets the warm-up event.
            string[] eventTypes = i == 0 ? ["load.0", "warmup"] : [$"load.{i}"];
            using var created = (await client.PostAsJsonAsync("/v1/endpoints", new { url = $"{receiver.Url}/hook/{i}", eventTypes, maxConcurrency = 50 })).EnsureSuccessStatusCode();
            receiver.Secrets[i] = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
        }
        if (withSlow)
            (await client.PostAsJsonAsync("/v1/endpoints", new { url = $"{receiver.Url}/slow", eventTypes = new[] { "slow" } })).EnsureSuccessStatusCode();
    }

    private static async Task<string?> PostAsync(HttpClient client, string type, int number)
    {
        try
        {
            using var response = await client.PostAsJsonAsync("/v1/events", new { type, payload = new { number, text = "A small example payload." } });
            return response.StatusCode == HttpStatusCode.Accepted
                ? (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString() : null;
        }
        catch (HttpRequestException) { return null; }
        catch (TaskCanceledException) { return null; }
    }

    private static Process StartProcess(string project, string connection, string? url)
    {
        // The build folder of the project itself has the correct runtime files.
        var folder = AppContext.BaseDirectory.Replace(Path.Combine("tools", "Hookline.LoadTest"), Path.Combine("src", project));
        var start = new ProcessStartInfo("dotnet", [Path.Combine(folder, project + ".dll")])
        { RedirectStandardOutput = true, WorkingDirectory = folder };
        start.Environment["Hookline__ConnectionString"] = connection;
        start.Environment["Hookline__MasterKey"] = MasterKey;
        start.Environment["Hookline__AdminKey"] = AdminKey;
        start.Environment["Hookline__RequireHttps"] = "false";
        start.Environment["Hookline__AllowedPrivateHosts__0"] = "127.0.0.1";
        // Shorter times than the defaults, so that the test sees expired leases and retries in seconds.
        start.Environment["Hookline__RequestTimeout"] = "00:00:03";
        start.Environment["Hookline__Lease"] = "00:00:08";
        start.Environment["Hookline__BackoffBase"] = "00:00:00.500";
        start.Environment["Logging__LogLevel__Default"] = "Error";
        if (url is not null) start.Environment["ASPNETCORE_URLS"] = url;
        var process = Process.Start(start)!;
        process.OutputDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        return process;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan limit, string message)
    {
        for (var deadline = DateTime.UtcNow + limit; DateTime.UtcNow < deadline; await Task.Delay(100))
        {
            try { if (await condition()) return; }
            catch (HttpRequestException) { }
        }
        throw new TimeoutException(message);
    }

    private sealed class Receiver : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private int _badSignatures, _warmUps;
        public ConcurrentDictionary<string, int> Counts { get; } = new();
        public string[] Secrets { get; } = new string[Endpoints];
        public int BadSignatures => _badSignatures;
        public int WarmUps => _warmUps;
        public string Url => _app.Urls.Single();

        private Receiver(Scenario scenario)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            _app = builder.Build();
            _app.MapPost("/slow", async (HttpContext http) =>
            {
                try { await Task.Delay(Timeout.Infinite, http.RequestAborted); } catch (OperationCanceledException) { }
            });
            _app.MapPost("/hook/{endpoint:int}", async (int endpoint, HttpRequest request) =>
            {
                using var reader = new StreamReader(request.Body);
                var body = await reader.ReadToEndAsync();
                var id = request.Headers[WebhookSignature.IdHeader].ToString();
                if (!WebhookSignature.Verify(Secrets[endpoint], id, request.Headers[WebhookSignature.TimestampHeader],
                        request.Headers[WebhookSignature.SignatureHeader], body, DateTimeOffset.UtcNow))
                {
                    Interlocked.Increment(ref _badSignatures);
                    return Results.Unauthorized();
                }
                if (Random.Shared.NextDouble() < scenario.FailureRate) return Results.StatusCode(503);
                if (body.StartsWith("{\"type\":\"warmup\"", StringComparison.Ordinal)) Interlocked.Increment(ref _warmUps);
                else Counts.AddOrUpdate(id, 1, (_, n) => n + 1);
                // The event has its effect before the answer. A kill during this delay causes a duplicate, like in real life.
                await Task.Delay(scenario.ReceiverDelay);
                return Results.Ok();
            });
        }

        public static async Task<Receiver> StartAsync(Scenario scenario)
        {
            var receiver = new Receiver(scenario);
            await receiver._app.StartAsync();
            return receiver;
        }

        public async ValueTask DisposeAsync()
        {
            using var now = new CancellationTokenSource(0);
            await _app.StopAsync(now.Token);
            await _app.DisposeAsync();
        }
    }
}
