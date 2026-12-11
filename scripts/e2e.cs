#:package Azure.Messaging.ServiceBus
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true

// End-to-end verification against the running local stack. Usage (from the repository root):
//   dotnet run scripts/e2e.cs
// Emails go to Mailpit only. The execution service container is killed and restarted once.
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Azure.Messaging.ServiceBus;

const string Workflows = "http://localhost:5101";
const string Executions = "http://localhost:5102";
const string Mailpit = "http://localhost:8025";
const string Mock = "http://localhost:8090";
const string Queue = "workflow-executions";
const string ServiceBus =
    "Endpoint=sb://localhost;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";

var run = Guid.NewGuid().ToString("N")[..8];
var failures = 0;
using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
var created = new List<string>();

var password = File.ReadAllLines(".local/dev-credentials.txt").Single(l => l.StartsWith("admin="))["admin=".Length..];
var token = (await Json(await http.PostAsJsonAsync($"{Workflows}/api/dev/token", new { username = "admin", password })))["accessToken"]!;
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (string)token!);

// 1, 2, 3, 7, 9, 10, 11: one workflow through the whole pipeline
var recipient = $"e2e-{run}@example.test";
var main = await CreateWorkflow("main", Manual(),
    Http($"/echo/{run}", "GET"),
    Http($"/never/{run}", "GET", condition: new { field = "trigger.amount", @operator = "GreaterThan", value = "100" }),
    Step("mail", "EmailNotification", new() { ["to"] = recipient, ["subject"] = $"E2E {run}", ["body"] = "Hello" },
        new { field = "steps.1.statusCode", @operator = "EqualTo", value = "200" }),
    Step("report", "ReportGeneration", new() { ["reportName"] = "../e2e report", ["format"] = "json" }));
var mainId = await Trigger(main, """{"amount":50}""");
var execution = await Finish(mainId);
Check("1-3  Manual trigger -> Service Bus -> gRPC snapshot -> Succeeded", Status(execution) == "Succeeded" && (string?)execution["workflowName"] == $"e2e main {run}");
Check("7    HTTP action called the permitted mock service", await MockCalls($"/echo/{run}") == 1);
Check("11   Unmet condition skipped the step", StepStatus(execution, 1) == "Skipped" && await MockCalls($"/never/{run}") == 0);
var mail = await Json(await http.GetAsync($"{Mailpit}/api/v1/search?query={Uri.EscapeDataString($"to:{recipient}")}"));
Check("9    Email reached Mailpit", mail["messages"]!.AsArray().Count == 1);
var report = (await Json(await http.GetAsync($"{Executions}/api/executions/{mainId}/reports")))[0]!;
var download = await http.GetAsync($"{Executions}/api/reports/{report["id"]}");
var bytes = await download.Content.ReadAsByteArrayAsync();
Check("10   Report downloaded from Azurite matches the uploaded bytes",
    bytes.Length > 0 && Convert.ToHexStringLower(SHA256.HashData(bytes)) == (string?)report["sha256"]
    && download.Content.Headers.ContentDisposition!.FileName!.Trim('"') == "e2e-report.json");
using (var anonymous = new HttpClient())
{
    Check("10b  Report download requires authentication",
        (await anonymous.GetAsync($"{Executions}/api/reports/{report["id"]}")).StatusCode == HttpStatusCode.Unauthorized
        && !(await anonymous.GetAsync("http://localhost:10000/devstoreaccount1/reports?restype=container&comp=list")).IsSuccessStatusCode);
}

// 4, 5: webhook
var path = $"e2e-{run}";
var hook = await CreateWorkflow("webhook", new { type = "Webhook", webhookPath = path }, Http($"/hook/{run}", "GET"));
var secret = (string)(await Json(await http.PostAsync($"{Workflows}/api/workflows/{hook}/webhook-secret", null)))["secret"]!;
var first = await Webhook(path, secret, "key-1");
var again = await Webhook(path, secret, "key-1");
Check("4    Valid webhook accepted and idempotent",
    first.StatusCode == HttpStatusCode.Accepted && Id(await Json(first)) is var hookId && hookId == Id(await Json(again))
    && Status(await Finish(hookId)) == "Succeeded");
Check("5    Wrong or missing webhook secret rejected",
    (await Webhook(path, "wrong", null)).StatusCode == HttpStatusCode.Unauthorized
    && (await Webhook(path, null, null)).StatusCode == HttpStatusCode.Unauthorized);
Check("5b   Oversized webhook payload rejected",
    (await Webhook(path, secret, null, new string('x', 70_000))).StatusCode == HttpStatusCode.RequestEntityTooLarge);
await http.PostAsync($"{Workflows}/api/workflows/{hook}/disable", null);
Check("5c   Disabled workflow rejects webhooks", (await Webhook(path, secret, null)).StatusCode == HttpStatusCode.Conflict);

// 6: schedule
var scheduled = await CreateWorkflow("schedule", new { type = "Scheduled", cronExpression = "0/3 * * * * ?", timeZone = "UTC" }, Http($"/tick/{run}", "GET"));
var ticked = await WaitUntil(async () => await MockCalls($"/tick/{run}") >= 2, 30);
await http.PostAsync($"{Workflows}/api/workflows/{scheduled}/disable", null);
await Task.Delay(6000);
var ticksAfterDisable = await MockCalls($"/tick/{run}");
await Task.Delay(7000);
Check("6    Quartz ran the schedule, and stopped when disabled", ticked && await MockCalls($"/tick/{run}") == ticksAfterDisable);

// 8, 12, 13: HTTP failure modes
foreach (var url in new[] { "http://sqlserver:1433/", "http://169.254.169.254/latest/meta-data", "http://127.0.0.1:8080/health/live", "http://workflow-service:8080/" })
{
    var blocked = await RunOnce("ssrf", Step("call", "HttpRequest", new() { ["url"] = url, ["method"] = "GET" }));
    Check($"8    SSRF blocked: {url}", Status(blocked) == "Failed" && ((string?)blocked["error"])!.Contains("not allowed"));
}

var redirect = await RunOnce("redirect", Http("/redirect", "GET"));
Check("8b   Redirect not followed", Status(redirect) == "Failed" && ((string?)redirect["error"])!.Contains("302"));
var flaky = await RunOnce("flaky", Http($"/flaky/{run}/2", "GET"));
Check("12   Transient failure retried until success (3 attempts)", Status(flaky) == "Succeeded" && (int)flaky["steps"]![0]!["output"]!["attempts"]! == 3);
var broken = await RunOnce("broken", Http($"/status/500", "POST"), Http($"/after/{run}", "GET"));
Check("13   Permanent failure recorded, later steps not run", Status(broken) == "Failed" && StepStatus(broken, 1) == "Skipped" && broken["error"] is not null);

// 14: duplicate delivery
var duplicate = new ServiceBusMessage(BinaryData.FromObjectAsJson(new { ExecutionId = mainId, WorkflowId = main }));
await using (var client = new ServiceBusClient(ServiceBus))
{
    await client.CreateSender(Queue).SendMessageAsync(duplicate);
    await client.CreateSender(Queue).SendMessageAsync(new ServiceBusMessage("not json") { MessageId = $"bad-{run}" });
    await Task.Delay(5000);
    var history = await Json(await http.GetAsync($"{Executions}/api/executions?workflowId={main}"));
    Check("14   Duplicate delivery created no execution and repeated nothing",
        (int)history["totalCount"]! == 1 && await MockCalls($"/echo/{run}") == 1);
    var dead = await client.CreateReceiver(Queue, new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter }).PeekMessagesAsync(100);
    Check("2b   Malformed message dead-lettered", dead.Any(m => m.MessageId == $"bad-{run}" && m.DeadLetterReason == "InvalidMessage"));
}

// 15: worker killed mid-step, with another request accepted while it is down
var slow = await CreateWorkflow("slow", Manual(), Http($"/slow/5/{run}", "GET"), Http($"/slow-done/{run}", "GET"));
var interrupted = await Trigger(slow);
await WaitUntil(async () => await MockCalls($"/slow/5/{run}") == 1, 20);
Docker("kill execution-service");
var whileDown = await Trigger(slow);
Docker("start execution-service");
var resumed = await Finish(interrupted, 90);
Check("15   Killed worker: interrupted and waiting executions both completed",
    Status(resumed) == "Succeeded" && Status(await Finish(whileDown, 60)) == "Succeeded" && await MockCalls($"/slow/5/{run}") == 3);

// 16, 17: history, statistics and Phase 1 behaviour
var statistics = await Json(await http.GetAsync($"{Executions}/api/executions/statistics?workflowId={slow}"));
Check("16   History and statistics are correct", (int)statistics["total"]! == 2 && (int)statistics["succeeded"]! == 2 && (double)statistics["averageDurationMs"]! > 0);
var listed = await Json(await http.GetAsync($"{Workflows}/api/workflows?search={run}&pageSize=100"));
var rejectedUpdate = await http.DeleteAsync($"{Workflows}/api/workflows/{main}");
Check("17   Phase 1 listing and lifecycle rules still work", (int)listed["totalCount"]! == created.Count && rejectedUpdate.StatusCode == HttpStatusCode.Conflict);

foreach (var id in created)
{
    await http.PostAsync($"{Workflows}/api/workflows/{id}/disable", null);
    await http.DeleteAsync($"{Workflows}/api/workflows/{id}");
}

Console.WriteLine(failures == 0 ? "\nAll checks passed." : $"\n{failures} check(s) FAILED.");
return failures == 0 ? 0 : 1;

void Check(string name, bool passed)
{
    failures += passed ? 0 : 1;
    Console.WriteLine($"[{(passed ? "PASS" : "FAIL")}] {name}");
}

static object Manual() => new { type = "Manual" };

static object Step(string name, string actionType, Dictionary<string, string> configuration, object? condition = null) =>
    new { name, actionType, configuration, condition };

static object Http(string mockPath, string method, object? condition = null) =>
    Step("call", "HttpRequest", new() { ["url"] = $"http://mock-http:8080{mockPath}", ["method"] = method }, condition);

static string Status(JsonNode execution) => (string)execution["status"]!;
static string StepStatus(JsonNode execution, int index) => (string)execution["steps"]![index]!["status"]!;
static string Id(JsonNode node) => (string)node["id"]!;

async Task<string> CreateWorkflow(string name, object trigger, params object[] steps)
{
    var workflow = await Json(await http.PostAsJsonAsync($"{Workflows}/api/workflows", new { name = $"e2e {name} {run}", trigger, steps }));
    created.Add(Id(workflow));
    await Json(await http.PostAsync($"{Workflows}/api/workflows/{Id(workflow)}/enable", null));
    return Id(workflow);
}

async Task<string> Trigger(string workflowId, string? payload = null) =>
    Id(await Json(await http.PostAsync(
        $"{Workflows}/api/workflows/{workflowId}/execution-requests",
        payload is null ? null : new StringContent(payload, new MediaTypeHeaderValue("application/json")))));

async Task<JsonNode> RunOnce(string name, params object[] steps) => await Finish(await Trigger(await CreateWorkflow(name, Manual(), steps)));

async Task<JsonNode> Finish(string id, int seconds = 40)
{
    JsonNode? last = null;
    await WaitUntil(async () =>
    {
        try
        {
            var response = await http.GetAsync($"{Executions}/api/executions/{id}");
            last = response.IsSuccessStatusCode ? await Json(response) : last;
        }
        catch (HttpRequestException)
        {
            // The service is restarting.
        }

        return last is not null && Status(last) is "Succeeded" or "Failed";
    }, seconds);
    return last ?? throw new InvalidOperationException($"Execution {id} never appeared.");
}

async Task<HttpResponseMessage> Webhook(string webhookPath, string? webhookSecret, string? key, string value = "x")
{
    using var anonymous = new HttpClient();
    if (webhookSecret is not null) anonymous.DefaultRequestHeaders.Add("X-Webhook-Secret", webhookSecret);
    if (key is not null) anonymous.DefaultRequestHeaders.Add("Idempotency-Key", key);
    return await anonymous.PostAsJsonAsync($"{Workflows}/api/webhooks/{webhookPath}", new Dictionary<string, string> { ["value"] = value });
}

async Task<int> MockCalls(string mockPath) => (int)(await Json(await http.GetAsync($"{Mock}/calls{mockPath}")))["count"]!;

static async Task<bool> WaitUntil(Func<Task<bool>> condition, int seconds)
{
    var deadline = DateTime.UtcNow.AddSeconds(seconds);
    while (DateTime.UtcNow < deadline)
    {
        if (await condition()) return true;
        await Task.Delay(400);
    }

    return false;
}

static async Task<JsonNode> Json(HttpResponseMessage response)
{
    var text = await response.Content.ReadAsStringAsync();
    return response.IsSuccessStatusCode
        ? JsonNode.Parse(text)!
        : throw new InvalidOperationException($"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri} -> {(int)response.StatusCode}: {text}");
}

static void Docker(string arguments)
{
    using var process = Process.Start("docker", $"compose {arguments}");
    process.WaitForExit();
}
