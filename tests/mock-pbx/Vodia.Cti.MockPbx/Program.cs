using Vodia.Cti.MockPbx;

// Stand-alone mock PBX for manual tests and the Windows TAPI test procedure.
//   dotnet run --project tests/mock-pbx/Vodia.Cti.MockPbx -- --port 8080 --domain example.com --extension 101
// A random test password is generated per run and printed once; nothing is persisted.

var port = 8080;
var domain = "example.com";
var extension = "101";
for (var i = 0; i + 1 < args.Length; i += 2)
{
    switch (args[i])
    {
        case "--port": port = int.Parse(args[i + 1], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--domain": domain = args[i + 1]; break;
        case "--extension": extension = args[i + 1]; break;
    }
}

var state = new MockPbxState { Vodia70Mode = args.Contains("--vodia70") }; // behave like a real Vodia 70.x
if (state.Vodia70Mode) Console.WriteLine("Mode: Vodia 70.x (no call-state pushes, 70.x call objects)");
var account = state.AddAccount(domain, extension);
await using var server = await MockPbxServer.StartAsync(port, state, verboseLogging: true);
Console.WriteLine($"Mock Vodia PBX listening on {server.BaseAddress} (loopback only)");
Console.WriteLine($"Test account: {extension}@{domain}  password (this run only): {account.Password}");
Console.WriteLine("Simulate an incoming call:");
Console.WriteLine($"  curl -X POST {server.BaseAddress}_mock/incoming -H \"Content-Type: application/json\" -d \"{{\\\"domain\\\":\\\"{domain}\\\",\\\"extension\\\":\\\"{extension}\\\",\\\"from\\\":\\\"+4319999999\\\",\\\"name\\\":\\\"Test Caller\\\"}}\"");
Console.WriteLine("Press Ctrl+C to stop.");
var done = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.TrySetResult(); };
await done.Task;
