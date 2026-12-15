using Medoz.AiTuber.Core;
using Microsoft.Data.Sqlite;

// Test-only subprocess harness, never invokes network/LLM/audio/application entrypoints.
if (args[0] == "append")
{
    var memory = new SharedMemory(args[1], 10000, "test");
    Console.WriteLine("ready");
    while (Console.ReadLine() is { } tweet)
    {
        memory.AddTweet(tweet);
        Console.WriteLine("committed");
    }
}
else if (args[0] == "crash")
{
    using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = args[1], Pooling = false }.ToString());
    c.Open();
    using var tx = c.BeginTransaction();
    using var cmd = c.CreateCommand(); cmd.Transaction = tx;
    cmd.CommandText = "UPDATE memories SET summary='uncommitted-damage',document='uncommitted-damage'";
    cmd.ExecuteNonQuery();
    File.WriteAllText(args[2], "ready");
    await Task.Delay(Timeout.Infinite);
}
