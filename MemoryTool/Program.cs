using System.Text.Json;
using Medoz.AiTuber.Core;

// Local operator maintenance. No publication or persona writes. Only `semantic-review --use-llm` calls the configured LLM.
// Key material is never printed; only key ids (fingerprints) and file paths.
if (args.Length == 0 || args.Contains("--help"))
{
    Console.WriteLine("MemoryTool init|backup|list|status [--memory <legacy memory.json path> --persona <slug>]");
    Console.WriteLine("MemoryTool restore --snapshot <id.snapshot.json> --destination <NEW directory/memory.json> --persona <slug> [--snapshot-key-file <key file>]");
    Console.WriteLine("MemoryTool retention [--apply] [--memory <legacy memory.json path> --persona <slug>]");
    Console.WriteLine("  Expiry pass for when no app is running. Default is a read-only preview; --apply tombstones expired records.");
    Console.WriteLine("  Never creates or migrates a database. Safe to call from an OS scheduler (see docs/memory-operations.md).");
    Console.WriteLine("Restore quarantines all surviving records as Pending/Operator. Reconcile deletions and review before use.");
    Console.WriteLine();
    Console.WriteLine("Opt-in encryption (docs/memory-encryption.md). Stop every app that uses the memory before migrate/rotate:");
    Console.WriteLine("MemoryTool key init|verify|rotate [--memory ... --persona ...]");
    Console.WriteLine("MemoryTool key export-recovery --out <NEW file>   (unprotected copy: move it offline, then delete it)");
    Console.WriteLine("MemoryTool key import --from <recovery file>      (restores the key file; never overwrites)");
    Console.WriteLine("MemoryTool encryption status|migrate [--memory ... --persona ...]");
    Console.WriteLine("MemoryTool encryption export-plaintext --destination <NEW directory/memory.json>");
    Console.WriteLine("  migrate copies memory.sqlite3 into a verified memory.enc.sqlite3; the plaintext file is never changed or deleted.");
    Console.WriteLine();
    Console.WriteLine("MemoryTool semantic-review [--use-llm] [--apply] [--limit N] [--memory ... --persona ...]");
    Console.WriteLine("  Opt-in contradiction/paraphrase/fact-proposal review of pending candidates by the configured LLM.");
    Console.WriteLine("  Without --use-llm nothing is sent (plan only). --apply records results; nothing is ever approved or deleted.");
    Console.WriteLine();
    Console.WriteLine("MemoryTool schedule --platform windows|systemd [--every-hours 6] [--at 04:30] [--exe <path>] [--workdir <path>]");
    Console.WriteLine("                    [--env-file <path>] [--out <NEW directory>] [--memory ... --persona ...]");
    Console.WriteLine("  Prints (or writes into a new directory) a Task Scheduler XML / systemd units for `retention --apply` and");
    Console.WriteLine("  the commands to register them. It never registers, enables or runs an OS job.");
    return args.Length == 0 ? 1 : 0;
}
try
{
    string command = args[0];
    string? sub = command is "key" or "encryption" ? (args.Length > 1 ? args[1] : throw new ArgumentException("Missing subcommand.")) : null;
    var options = args.Skip(sub is null ? 1 : 2).ToArray();
    bool apply = command is "retention" or "semantic-review" && options.Contains("--apply");
    bool useLlm = command == "semantic-review" && options.Contains("--use-llm");
    if (options.Count(a => a == "--use-llm") > (useLlm ? 1 : 0)) throw new ArgumentException("Invalid or duplicate option.");
    if (useLlm) options = options.Where(a => a != "--use-llm").ToArray();
    if (options.Count(a => a == "--apply") > (apply ? 1 : 0)) throw new ArgumentException("Invalid or duplicate option.");
    if (apply) options = options.Where(a => a != "--apply").ToArray();
    var supplied = new Dictionary<string, string>(StringComparer.Ordinal);
    string[] known = ["--memory", "--persona", "--snapshot", "--destination", "--snapshot-key-file", "--out", "--from", "--limit",
        "--platform", "--every-hours", "--at", "--exe", "--workdir", "--env-file"];
    for (int i = 0; i < options.Length; i += 2)
    {
        if (i + 1 == options.Length || !known.Contains(options[i]) || !supplied.TryAdd(options[i], options[i + 1]))
            throw new ArgumentException("Invalid or duplicate option.");
    }
    string Require(string key) => supplied.GetValueOrDefault(key) ?? throw new ArgumentException($"Required: {key}");
    void Allow(params string[] keys)
    {
        if (supplied.Keys.Except(keys).Any()) throw new ArgumentException("Unknown command or incompatible option.");
    }
    var config = AppConfig.LoadFromEnvironment();
    var json = new JsonSerializerOptions { WriteIndented = true };
    if (command == "restore")
    {
        Allow("--snapshot", "--destination", "--persona", "--snapshot-key-file");
        string persona = Require("--persona");
        var snapshotKey = supplied.TryGetValue("--snapshot-key-file", out var keyFile) ? MemoryKeyFile.Read(keyFile, persona) : null;
        Console.WriteLine(SqliteMemoryStore.RestoreSnapshot(Require("--snapshot"), Require("--destination"), persona, config.Memory,
            snapshotKey: snapshotKey));
        Console.WriteLine("Recovered records require deletion reconciliation and operator review; none are recalled automatically.");
        return 0;
    }
    string resolvedPersona, legacy;
    if (supplied.ContainsKey("--memory") || supplied.ContainsKey("--persona"))
    {
        resolvedPersona = Require("--persona"); legacy = Require("--memory");
        // An explicit path must not bypass the selected persona's policy on import or LLM export.
        if (command == "init" || command == "semantic-review" && useLlm)
        {
            var package = PersonaPackage.Load(config.PersonaDir);
            if (package.Manifest.Slug != resolvedPersona)
                throw new ArgumentException("PERSONA_DIR must match --persona for import or external review.");
            config = config.ApplyPersona(package.Manifest);
        }
    }
    else
    {
        var package = PersonaPackage.Load(config.PersonaDir);
        resolvedPersona = package.Manifest.Slug;
        legacy = Path.Combine(config.DataDir, resolvedPersona, "memory.json");
        config = config.ApplyPersona(package.Manifest); // persona banned words for the semantic-review filter
    }
    string personaId = resolvedPersona;
    if (command == "key") return Key(sub!);
    if (command == "encryption") return Encryption(sub!);
    if (command == "semantic-review") return await SemanticReview();
    if (command == "schedule") return Schedule();
    if (command is not ("init" or "backup" or "list" or "status" or "retention")) throw new ArgumentException("Unknown command or incompatible option.");
    Allow("--memory", "--persona");
    var store = new SqliteMemoryStore(legacy, personaId, config.Memory, new ModerationFilter(config.BannedWords));
    if (command == "init") store.Initialize();
    if (command is "status" or "init")
    {
        var status = store.BackupStatus();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            store.PersonaId, store.DatabasePath, Exists = File.Exists(store.DatabasePath),
            status.Snapshots, status.InvalidatedCopies, status.LegacySourcePreserved,
            status.MigrationCopyPreserved, status.AutomaticSnapshotFailed, status.MigrationCleanupFailed
        }, json));
        return 0;
    }
    if (command == "retention")
    {
        var preview = store.PreviewRetention();
        // Apply only to an existing database: never create or migrate one from a scheduled call.
        int? expired = apply && preview.DatabaseExists ? store.ApplyRetention() : null;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Mode = apply ? "apply" : "preview", preview.DatabaseExists, preview.ActiveRecords, preview.WouldExpire,
            Expired = expired, preview.RetentionDays, preview.EvaluatedAt,
        }, json));
        return 0;
    }
    object result = command switch
    {
        "backup" => store.CreateSnapshot(),
        "list" => store.ListSnapshots(),
        _ => store.BackupStatus(),
    };
    Console.WriteLine(JsonSerializer.Serialize(result, json));
    return 0;

    int Key(string action)
    {
        // Key commands always act on the encrypted configuration, even before MEMORY_DB_ENCRYPTION=1 is set.
        var policy = config.Memory with { EncryptionEnabled = true };
        string keyPath = MemoryKeyFile.ResolvePath(policy, personaId);
        switch (action)
        {
            case "init":
            {
                Allow("--memory", "--persona");
                if (policy.DatabaseKey is not null) throw new ArgumentException("MEMORY_DB_KEY is set; a key file is not used.");
                var key = MemoryDatabaseKey.Generate();
                MemoryKeyFile.Write(keyPath, key, personaId); // CreateNew: an existing key file is never replaced.
                Console.WriteLine(JsonSerializer.Serialize(new { Created = keyPath, KeyId = key.KeyId,
                    Next = "Run `MemoryTool key export-recovery --out <file>` and store the copy offline before enabling encryption." }, json));
                return 0;
            }
            case "export-recovery":
            {
                Allow("--memory", "--persona", "--out");
                var key = MemoryKeyFile.Resolve(policy, personaId)!;
                MemoryKeyFile.WriteRecovery(Require("--out"), key, personaId);
                Console.WriteLine(JsonSerializer.Serialize(new { Recovery = Path.GetFullPath(Require("--out")), KeyId = key.KeyId,
                    Warning = "Unprotected key: move it to offline storage and delete this local copy." }, json));
                return 0;
            }
            case "import":
            {
                Allow("--memory", "--persona", "--from");
                if (policy.DatabaseKey is not null) throw new ArgumentException("MEMORY_DB_KEY is set; a key file is not used.");
                var key = MemoryKeyFile.Read(Require("--from"), personaId);
                var expected = new SqliteMemoryStore(legacy, personaId, config.Memory with { EncryptionEnabled = false, KeyFile = null, DatabaseKey = null })
                    .EncryptionStatusReport().ExpectedKeyId;
                if (expected is not null && expected != key.KeyId)
                    throw new MemoryKeyException($"The recovery key {key.KeyId} does not match the encrypted database ({expected}).");
                var check = new SqliteMemoryStore(legacy, personaId, policy with { DatabaseKey = key, KeyFile = null });
                if (File.Exists(check.EncryptedDatabasePath)) check.VerifyEncrypted(); // a missing sidecar is not proof of a matching key
                MemoryKeyFile.Write(keyPath, key, personaId);
                Console.WriteLine(JsonSerializer.Serialize(new { Imported = keyPath, KeyId = key.KeyId }, json));
                return 0;
            }
            case "verify":
            {
                Allow("--memory", "--persona");
                var store = new SqliteMemoryStore(legacy, personaId, policy);
                bool exists = File.Exists(store.EncryptedDatabasePath);
                var status = store.EncryptionStatusReport();
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    KeyId = store.KeyId, KeyReadable = true, EncryptedDatabaseExists = exists,
                    status.ExpectedKeyId,
                    FingerprintMatches = status.ExpectedKeyId is null || status.ExpectedKeyId == store.KeyId,
                    Database = exists ? store.VerifyEncrypted() : null,
                    PendingRotationKey = File.Exists(keyPath + ".next") ? keyPath + ".next" : null,
                }, json));
                return 0;
            }
            case "rotate":
            {
                Allow("--memory", "--persona");
                if (policy.DatabaseKey is not null) throw new ArgumentException("Rotation manages key files; with MEMORY_DB_KEY, rotate via a key file first.");
                var store = new SqliteMemoryStore(legacy, personaId, policy);
                string next = keyPath + ".next";
                string retiredKey = keyPath + ".retired-" + store.KeyId;
                if (File.Exists(next) || File.Exists(retiredKey)) throw new IOException("A previous rotation is incomplete; see docs/memory-encryption.md (recovery).");
                var newKey = MemoryDatabaseKey.Generate();
                MemoryKeyFile.Write(next, newKey, personaId);
                // Keep the new key on every failure: a crash or failed rollback may already have installed its DB.
                MemoryEncryptionResult rotated = store.RotateKey(newKey);
                File.Move(keyPath, retiredKey, overwrite: false);
                File.Move(next, keyPath, overwrite: false);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    rotated.KeyId, rotated.Records, RetiredDatabase = rotated.PreservedPath, RetiredKeyFile = retiredKey,
                    Next = "Export a new recovery copy. Keep the retired key while old snapshots/retired DB are needed; destroy both together afterwards.",
                }, json));
                return 0;
            }
            default: throw new ArgumentException("Unknown key subcommand.");
        }
    }

    int Schedule()
    {
        Allow("--memory", "--persona", "--platform", "--every-hours", "--at", "--exe", "--workdir", "--env-file", "--out");
        var schedule = new MaintenanceSchedule
        {
            Platform = Require("--platform"),
            ExecutablePath = supplied.GetValueOrDefault("--exe") ?? Environment.ProcessPath ?? throw new ArgumentException("Required: --exe"),
            WorkingDirectory = supplied.GetValueOrDefault("--workdir") ?? Directory.GetCurrentDirectory(),
            PersonaSlug = personaId,
            MemoryPath = supplied.ContainsKey("--memory") ? legacy : Path.GetFullPath(legacy),
            IntervalHours = supplied.TryGetValue("--every-hours", out var h) ? int.TryParse(h, out var hours) ? hours : throw new ArgumentException("--every-hours must be an integer.") : 6,
            StartAt = supplied.TryGetValue("--at", out var at) ? TimeOnly.TryParseExact(at, "HH:mm", out var t) ? t : throw new ArgumentException("--at must be HH:mm.") : new TimeOnly(4, 30),
            EnvironmentFile = supplied.GetValueOrDefault("--env-file"),
        };
        schedule.Validate();
        var files = schedule.Platform == "windows"
            ? new[] { (Name: schedule.UnitName + ".xml", Text: schedule.RenderWindowsTaskXml(), Encoding: (System.Text.Encoding)System.Text.Encoding.Unicode) }
            : new[] { (Name: schedule.UnitName + ".service", Text: schedule.RenderSystemdService(), Encoding: (System.Text.Encoding)new System.Text.UTF8Encoding(false)),
                      (Name: schedule.UnitName + ".timer", Text: schedule.RenderSystemdTimer(), Encoding: (System.Text.Encoding)new System.Text.UTF8Encoding(false)) };
        string? outDir = supplied.GetValueOrDefault("--out");
        if (outDir is null)
        {
            foreach (var f in files) Console.WriteLine($"----- {f.Name} -----{Environment.NewLine}{f.Text}");
            Console.WriteLine("----- commands (run manually after review; nothing was registered) -----");
            foreach (var line in schedule.RegistrationCommands("<directory with the files above>")) Console.WriteLine(line);
            return 0;
        }
        outDir = Path.GetFullPath(outDir);
        if (Directory.Exists(outDir) || File.Exists(outDir)) throw new IOException("--out must be a new directory; nothing was overwritten.");
        Directory.CreateDirectory(outDir);
        foreach (var f in files)
        {
            using var stream = new FileStream(Path.Combine(outDir, f.Name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            byte[] bytes = [.. f.Encoding.GetPreamble(), .. f.Encoding.GetBytes(f.Text)];
            stream.Write(bytes);
        }
        Console.WriteLine(JsonSerializer.Serialize(new { Written = files.Select(f => Path.Combine(outDir, f.Name)),
            Commands = schedule.RegistrationCommands(outDir), Registered = false }, json));
        return 0;
    }

    async Task<int> SemanticReview()
    {
        Allow("--memory", "--persona", "--limit");
        int limit = supplied.TryGetValue("--limit", out var l) ? int.TryParse(l, out var n) && n is >= 1 and <= 200 ? n : throw new ArgumentException("--limit must be 1-200.") : 20;
        if (apply && !useLlm) throw new ArgumentException("--apply requires --use-llm.");
        var store = new SqliteMemoryStore(legacy, personaId, config.Memory, new ModerationFilter(config.BannedWords));
        if (!useLlm)
        {
            // Plan only: counts, no memory text, no network.
            var plan = store.SemanticReviewQueue(limit).Select(r => new { r.Id, Peers = store.PrepareSemanticReview(r.Id)?.Peers.Count ?? 0 }).ToList();
            Console.WriteLine(JsonSerializer.Serialize(new { Mode = "plan", Candidates = plan.Count, Items = plan,
                Note = "No LLM call was made. Re-run with --use-llm to send these candidates and related memories to the configured provider." }, json));
            return 0;
        }
        if (string.IsNullOrEmpty(config.LlmApiKey)) throw new ArgumentException($"{config.LlmApiKeyEnvName} is not set.");
        var client = Medoz.MultiLLMClient.LLMClientFactory.CreateChatClient(config.LlmProvider, config.LlmApiKey, config.LlmModel);
        using var usage = Medoz.MultiLLMClient.LlmUsageMeter.Attach(client,
            Medoz.MultiLLMClient.LlmBudgetSettings.FromEnvironment(config.LlmProvider, config.LlmModel));
        usage.BudgetAlert += alert => Console.Error.WriteLine(alert.Describe());
        var reviewer = new MemorySemanticReviewer(client, new ModerationFilter(config.BannedWords));
        var results = await reviewer.ReviewPendingAsync(store, limit, apply);
        Console.WriteLine(JsonSerializer.Serialize(new { Mode = apply ? "apply" : "dry-run", Results = results, Usage = usage.Snapshot() }, json));
        return 0;
    }

    int Encryption(string action)
    {
        switch (action)
        {
            case "status":
            {
                Allow("--memory", "--persona");
                string? keyError = null;
                SqliteMemoryStore store;
                try { store = new SqliteMemoryStore(legacy, personaId, config.Memory, new ModerationFilter(config.BannedWords)); }
                catch (MemoryKeyException ex)
                {
                    keyError = ex.Message;
                    store = new SqliteMemoryStore(legacy, personaId, config.Memory with { EncryptionEnabled = false, KeyFile = null, DatabaseKey = null });
                }
                Console.WriteLine(JsonSerializer.Serialize(new { Status = store.EncryptionStatusReport(), KeyError = keyError }, json));
                return 0;
            }
            case "migrate":
            {
                Allow("--memory", "--persona");
                if (!config.Memory.EncryptionEnabled) throw new ArgumentException("Set MEMORY_DB_ENCRYPTION=1 (and a key) before migrating.");
                var result = new SqliteMemoryStore(legacy, personaId, config.Memory).MigrateToEncrypted();
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    Result = result,
                    Next = "Verify the apps with encryption enabled. The plaintext copies listed above are NOT encrypted and remain until the operator removes them.",
                }, json));
                return 0;
            }
            case "export-plaintext":
            {
                Allow("--memory", "--persona", "--destination");
                var result = new SqliteMemoryStore(legacy, personaId, config.Memory).ExportPlaintext(Require("--destination"));
                Console.WriteLine(JsonSerializer.Serialize(result, json));
                return 0;
            }
            default: throw new ArgumentException("Unknown encryption subcommand.");
        }
    }
}
catch (Exception ex) when (ex is MemoryKeyException or MemoryEncryptionMigrationRequiredException)
{
    // These messages contain paths and key ids only, never key material or memory content.
    Console.Error.WriteLine($"Memory maintenance failed: {ex.Message}");
    return 2;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or
    ArgumentException or JsonException or Microsoft.Data.Sqlite.SqliteException or PersonaLoadException or TimeoutException)
{
    Console.Error.WriteLine($"Memory maintenance failed ({ex.GetType().Name}). No existing recovery target was overwritten.");
    return 2;
}
