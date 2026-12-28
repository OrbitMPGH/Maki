using Maki.Api.Configuration;
using Maki.Api.Services;
using Maki.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Fails one save of an operation that has moved files, and keeps a copy of the files and the move journal as they
/// were at that moment, which is what a killed process leaves.
/// </summary>
internal sealed class CutOff(AppPaths paths, Func<DbContext, bool> at, params string[] folders) : SaveChangesInterceptor, IDisposable
{
    private readonly string _image = Path.Combine(Path.GetTempPath(), "maki-cutoff-" + Guid.NewGuid().ToString("N")[..8]);
    private string[] Folders => [.. folders, MoveJournal.Folder(paths)];

    public bool Fired { get; private set; }

    public string[] Notes => Directory.Exists(MoveJournal.Folder(paths)) ? Directory.GetFiles(MoveJournal.Folder(paths), "*.moves") : [];

    public void Dispose()
    {
        if (Directory.Exists(_image))
        {
            Directory.Delete(_image, recursive: true);
        }
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Fired || !at(eventData.Context!))
        {
            return ValueTask.FromResult(result);
        }

        Fired = true;
        foreach (var (folder, i) in Folders.Select((f, i) => (f, i)))
        {
            Copy(folder, Path.Combine(_image, i.ToString()));
        }

        throw new DbUpdateException("the disk is full");
    }

    /// <summary>
    /// Runs <paramref name="operation"/> into the failing save and checks that every file goes back, once by the
    /// operation itself and once by the recovery after a kill.
    /// </summary>
    public async Task AssertUndoneAsync(TestDb db, Func<MakiDbContext, Task> operation)
    {
        var before = Files();
        await using (var context = new MakiDbContext(
                         new DbContextOptionsBuilder<MakiDbContext>(db.Options).AddInterceptors(this).Options))
        {
            await Record.ExceptionAsync(() => operation(context));
        }

        Assert.True(Fired, "the operation never reached the save");
        Assert.Equal(before, Files());
        Assert.Empty(Notes);

        Kill();
        Assert.NotEqual(before, Files());
        Assert.Single(Notes);
        await RecoverAsync(db);
        Assert.Equal(before, Files());
        Assert.Empty(Notes);
    }

    /// <summary>Puts everything back to how it was at the failing save.</summary>
    private void Kill()
    {
        foreach (var (folder, i) in Folders.Select((f, i) => (f, i)))
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }

            Copy(Path.Combine(_image, i.ToString()), folder);
        }
    }

    public async Task RecoverAsync(TestDb db)
    {
        await using var context = db.NewContext();
        await MoveJournal.RecoverAsync(context, paths, NullLogger.Instance, CancellationToken.None);
    }

    private List<string> Files() =>
    [
        .. folders.Where(Directory.Exists)
            .SelectMany(f => Directory.EnumerateFiles(f, "*", SearchOption.AllDirectories))
            .Where(f => !f.EndsWith(".probe", StringComparison.Ordinal) && !f.StartsWith(paths.ConfigDir, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .Select(f => $"{f} {Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(File.ReadAllBytes(f)))}"),
    ];

    private static void Copy(string from, string to)
    {
        if (!Directory.Exists(from))
        {
            return;
        }

        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
        {
            // The journal is still open for writing.
            using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var target = File.Create(Path.Combine(to, Path.GetFileName(file)));
            source.CopyTo(target);
        }

        foreach (var directory in Directory.GetDirectories(from))
        {
            Copy(directory, Path.Combine(to, Path.GetFileName(directory)));
        }
    }
}
