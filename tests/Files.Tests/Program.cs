using DelkTools.Modules.Files;

var scratch = Directory.CreateTempSubdirectory("delktools-files-test-").FullName;
try
{
    var source = Directory.CreateDirectory(Path.Combine(scratch, "input")).FullName;
    var nested = Directory.CreateDirectory(Path.Combine(source, "nested")).FullName;
    Directory.CreateDirectory(Path.Combine(source, "empty"));
    var first = Path.Combine(source, "first.txt");
    var second = Path.Combine(nested, "second.txt");
    File.WriteAllText(first, "abc");
    File.WriteAllText(second, "abc");
    File.WriteAllText(Path.Combine(source, "different.txt"), "xyz");

    var inventory = FileInventory.Scan(source, true, null, CancellationToken.None);
    Check(inventory.Files.Count == 3 && inventory.Root.Bytes == 9, "scan and aggregate");
    Check(inventory.Folders.Any(item => item.Path.EndsWith("empty") && item.IsEmpty), "empty directory");
    var wanted = FileInventory.FindDuplicates(inventory.Files, CancellationToken.None);
    Check(wanted.Groups.Count == 1 && wanted.Groups[0].Count == 2, "duplicate content versus same size");
    var token = new CancellationToken(true);
    try
    {
        FileInventory.Scan(source, true, null, token);
        throw new InvalidOperationException("expected cancellation");
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine("PASS cancellation");
    }

    var output = Directory.CreateDirectory(Path.Combine(source, "sorted", "文档")).FullName;
    File.WriteAllText(Path.Combine(output, "first.txt"), "existing");
    var options = new OrganizeOptions(source, "sorted", OrganizeMode.Type, true, true,
        "", "", "nested", "different.*", "");
    var preview = OrganizeOperations.Preview(options, null, CancellationToken.None);
    var move = preview.Moves.Single();
    Check(move.Source.Path == first && move.Destination.EndsWith("first (2).txt"), "exclude and rename on collision");
    Check(File.Exists(first) && !File.Exists(move.Destination), "preview is read only");
    var log = new MoveJournal(Path.Combine(scratch, "journal"));
    var run = log.Execute(new[] { move }, source, CancellationToken.None);
    Check(run.Success == 1 && !File.Exists(first) && File.Exists(move.Destination), "execute preview");
    Check(new MoveJournal(Path.Combine(scratch, "journal")).History().Count == 1, "journal survives restart");
    File.WriteAllText(first, "collision");
    Check(log.Undo(run.Batch!, CancellationToken.None).Success == 0 && File.Exists(move.Destination), "undo preserves conflict");
    File.Delete(first);
    Check(log.Undo(run.Batch!, CancellationToken.None).Success == 1 && File.ReadAllText(first) == "abc", "undo restores source");
    Check(log.Undo(run.Batch!, CancellationToken.None).Success == 0, "undo repeat is safe");
    var stale = OrganizeOperations.Preview(options, null, CancellationToken.None).Moves.Single();
    File.AppendAllText(first, "changed");
    Check(log.Execute(new[] { stale }, source, CancellationToken.None).Success == 0 && File.Exists(first), "stale snapshot is rejected");

    var custom = options with { Mode = OrganizeMode.Extension, CustomRules = "*.txt = 自定义/文本" };
    Check(OrganizeOperations.Preview(custom, null, CancellationToken.None).Moves.Single().Destination
        .Contains(Path.Combine("自定义", "文本")), "custom rule destination");
    var renamed = options with { Mode = OrganizeMode.Rename, RenameTemplate = "{name}-{n}{ext}" };
    Check(Path.GetFileName(OrganizeOperations.Preview(renamed, null, CancellationToken.None).Moves.Single().Destination)
        == "first-1.txt", "rename template");
    try
    {
        OrganizeOperations.Preview(options with { CustomRules = "*.txt = ../../outside" }, null, CancellationToken.None);
        throw new InvalidOperationException("expected invalid relative rule");
    }
    catch (ArgumentException)
    {
        Console.WriteLine("PASS invalid destination rejected");
    }
}
finally
{
    Directory.Delete(scratch, true);
}

static void Check(bool result, string name)
{
    if (!result)
        throw new InvalidOperationException("FAIL " + name);
    Console.WriteLine("PASS " + name);
}
