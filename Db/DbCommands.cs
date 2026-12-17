namespace JobsScanner.Db;

// CLI: `--db-migrate` applies pending migrations; `--db-import` also moves the old JSON data files
// (last-scan.json, seen.json, status.json) into an empty DB, once.
public static class DbCommands
{
    public static async Task<int> RunAsync(string baseDir, VacancyDb db, bool import)
    {
        var applied = await db.MigrateAsync();
        Console.WriteLine(applied.Count > 0 ? "Migrations applied: " + string.Join(", ", applied) : "Schema is up to date");
        if (!import) return 0;

        var r = await new LegacyImporter(db).ImportAsync(baseDir);
        Console.WriteLine($"Imported: {r.Postings} postings -> {r.Vacancies} vacancies, " +
                          $"{r.LegacySeen} seen-only URLs, {r.Statuses} marks");
        return 0;
    }
}
