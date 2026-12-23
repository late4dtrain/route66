using System.Diagnostics;
using System.IO.Compression;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using MongoDB.Bson;
using MongoDB.Driver;
using Npgsql;
using RabbitMQ.Client;

// The controller translates only fixed exit codes into public diagnostics.
var stage = 10;
try
{
    await RunAsync();
    return 0;
}
catch (Exception error)
{
    Console.WriteLine(error.GetType().Name);
    // Provider errors and signed URLs must never reach the container logs.
    Console.Error.WriteLine("ACI readiness, execution or evidence transfer failed.");
    return stage;
}

static string Take(string name)
{
    var value = Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException();
    Environment.SetEnvironmentVariable(name, null);
    return value;
}

async Task RunAsync()
{
    var destination = Take("RESULT_URL");
    var binding = Take("EVIDENCE");
    var password = Take("TEST_PASSWORD");
    var sql = $"Server=127.0.0.1,1433;User ID=sa;Password={password};Encrypt=false;Connect Timeout=4";
    var postgres = $"Host=127.0.0.1;Username=route66;Password={password};Database=route66";
    var rabbit = $"amqp://route66:{password}@127.0.0.1:5672/";
    const string mongo = "mongodb://127.0.0.1:27017/?directConnection=true&replicaSet=route66";
    stage = 11;
    using var startup = new CancellationTokenSource(TimeSpan.FromMinutes(3));
    var token = startup.Token;
    await Task.WhenAll(Ready("SQL", async () =>
    {
        await using var connection = new SqlConnection(sql);
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "IF DB_ID('route66_tests') IS NULL CREATE DATABASE route66_tests";
        await command.ExecuteNonQueryAsync(token);
        connection.ChangeDatabase("route66_tests");
        command.CommandText = "SELECT 1";
        await command.ExecuteScalarAsync(token);
    }, token), Ready("Postgres", async () =>
    {
        await using var connection = new NpgsqlConnection(postgres);
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var query = new NpgsqlCommand("SELECT 1", connection, transaction);
        await query.ExecuteScalarAsync(token);
        await transaction.RollbackAsync(token);
    }, token), Ready("Rabbit", async () =>
    {
        await using var connection = await new ConnectionFactory { Uri = new Uri(rabbit) }.CreateConnectionAsync(token);
    }, token), Ready("Mongo", async () =>
    {
        using var client = new MongoClient("mongodb://127.0.0.1:27017/?directConnection=true&serverSelectionTimeoutMS=3000");
        var admin = client.GetDatabase("admin");
        var hello = await admin.RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1), cancellationToken: token);
        if (hello.GetValue("isWritablePrimary", false).AsBoolean && hello.GetValue("setName", "") == "route66")
            return;
        if (!hello.Contains("setName"))
            await admin.RunCommandAsync<BsonDocument>(new BsonDocument("replSetInitiate", new BsonDocument
            {
                { "_id", "route66" },
                { "members", new BsonArray { new BsonDocument { { "_id", 0 }, { "host", "localhost:27017" } } } }
            }), cancellationToken: token);
        throw new InvalidOperationException();
    }, token));

    stage = 12;
    Console.WriteLine("Services ready");
    var start = new ProcessStartInfo("dotnet")
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    start.ArgumentList.Add("vstest");
    start.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName!~Late4dTrain.Route66.AzureServiceBus.Tests.&FullyQualifiedName!~Late4dTrain.Route66.Sagas.Tests.AzureTable");
    start.ArgumentList.Add("--Logger:trx");
    start.ArgumentList.Add("--ResultsDirectory:reports");

    start.Environment["ROUTE66_SQLSERVER_CONNECTION_STRING"] = sql + ";Database=route66_tests";
    start.Environment["ROUTE66_POSTGRESQL_CONNECTION_STRING"] = postgres;
    start.Environment["ROUTE66_RABBITMQ_CONNECTION_STRING"] = rabbit;
    foreach (var prefix in new[] { "", "INBOX_", "OUTBOX_" })
        start.Environment[$"ROUTE66_{prefix}MONGODB_CONNECTION_STRING"] = mongo;
    var projects = XDocument.Load("src/Route66.slnx").Descendants("Project")
        .Select(project => (string?)project.Attribute("Path"))
        .OfType<string>()
        .Where(path => path.EndsWith(".Tests.csproj", StringComparison.Ordinal));
    foreach (var project in projects)
    {
        var directory = Path.GetDirectoryName(Path.Combine("src", project))!;
        var assembly = Path.Combine(directory, "bin/Release/net10.0", Path.GetFileNameWithoutExtension(project) + ".dll");
        if (assembly.EndsWith(".AzureServiceBus.Tests.dll", StringComparison.Ordinal))
            continue;
        stage = Path.GetFileName(directory) switch
        {
            "Late4dTrain.Route66.Core.Tests" => 20,
            "Late4dTrain.Route66.Inbox.Tests" => 21,
            "Late4dTrain.Route66.Operations.Tests" => 22,
            "Late4dTrain.Route66.Outbox.EntityFrameworkCore.Tests" => 23,
            "Late4dTrain.Route66.Outbox.Tests" => 24,
            "Route66.Perf.Tests" => 25,
            "Late4dTrain.Route66.Recovery.Tests" => 26,
            "Late4dTrain.Route66.Sagas.Tests" => 27,
            "Late4dTrain.Route66.Direct.Tests" => 28,
            "Late4dTrain.Route66.RabbitMq.Tests" => 29,
            _ => 30
        };
        Console.WriteLine(Path.GetFileName(directory));
        start.ArgumentList.Add(assembly);
        using var tests = Process.Start(start) ?? throw new InvalidOperationException();
        await Task.WhenAll(tests.StandardOutput.BaseStream.CopyToAsync(Stream.Null),
            tests.StandardError.BaseStream.CopyToAsync(Stream.Null), tests.WaitForExitAsync());
        if (tests.ExitCode != 0)
        {
            foreach (var report in Directory.EnumerateFiles("reports", "*.trx"))
            {
                var xml = XDocument.Load(report);
                foreach (var failure in xml.Descendants().Where(e =>
                             e.Name.LocalName == "UnitTestResult" && (string?)e.Attribute("outcome") == "Failed").Take(3))
                {
                    var method = xml.Descendants().First(e => e.Name.LocalName == "UnitTest" &&
                        (string?)e.Attribute("id") == (string?)failure.Attribute("testId"));
                    Console.WriteLine((string?)method.Elements().First(e => e.Name.LocalName == "TestMethod").Attribute("name"));
                    foreach (var type in System.Text.RegularExpressions.Regex.Matches(failure.Value, @"\b[A-Za-z]+Exception\b")
                                 .Select(match => match.Value).Distinct().Take(4))
                        Console.WriteLine(type);
                }
            }
            throw new InvalidOperationException();
        }
        start.ArgumentList.Remove(assembly);
    }

    stage = 40;
    using var stream = new MemoryStream();
    using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
    {
        using (var writer = new StreamWriter(archive.CreateEntry("binding").Open()))
            writer.Write(binding);
        var index = 0;
        foreach (var file in Directory.EnumerateFiles("reports", "*.trx"))
        {
            var report = XDocument.Load(file);
            report.Descendants().Where(x => x.Name.LocalName is "Output" or "ResultFiles" or "TestSettings"
                or "RunInfos" or "CollectorDataEntries").Remove();
            foreach (var attribute in report.Descendants().Attributes().ToList())
            {
                if (attribute.Name.LocalName is "computerName" or "runUser" or "codeBase" or "name" &&
                    attribute.Parent?.Name.LocalName != "TestMethod")
                    attribute.Remove();
                else if (attribute.Name.LocalName == "storage")
                    attribute.Value = Path.GetFileName(attribute.Value);
            }
            using var entry = archive.CreateEntry($"{index++}.trx").Open();
            report.Save(entry);
        }
    }
    stream.Position = 0;
    if (destination == "local")
    {
        await using var file = File.Create("/results/evidence.zip");
        await stream.CopyToAsync(file);
        return;
    }
    stage = 41;
    using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
    using var request = new HttpRequestMessage(HttpMethod.Put, destination) { Content = new StreamContent(stream) };
    request.Headers.Add("x-ms-blob-type", "BlockBlob");
    request.Headers.Add("x-ms-version", "2023-11-03");
    request.Headers.Add("If-None-Match", "*");
    using var response = await http.SendAsync(request);
    stage = (int)response.StatusCode switch
    {
        403 => 42,
        409 or 412 => 43,
        _ => 44
    };
    response.EnsureSuccessStatusCode();
}

static async Task Ready(string label, Func<Task> check, CancellationToken token)
{
    while (true)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            await check();
            Console.WriteLine(label + " ready");
            return;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), token);
        }
    }
}
