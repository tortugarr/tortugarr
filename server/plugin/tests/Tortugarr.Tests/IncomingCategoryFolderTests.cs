using Jellyfin.Plugin.Tortugarr.Services;
using Xunit;

namespace Tortugarr.Tests;

public class IncomingCategoryFolderTests
{
    private static string NewLibrary()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tg-incoming-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, ".incoming"));
        return dir;
    }

    [Fact]
    public void The_category_folder_gets_a_keep_file_so_empty_folder_cleanup_leaves_it()
    {
        var lib = NewLibrary();
        TortugarrService.EnsureCategoryFolder(Path.Combine(lib, ".incoming"), "sonarr");
        Assert.True(File.Exists(Path.Combine(lib, ".incoming", "sonarr", ".keep")));
        Directory.Delete(lib, true);
    }

    [Fact]
    public void A_second_call_keeps_what_is_there()
    {
        var lib = NewLibrary();
        var folder = Path.Combine(lib, ".incoming", "radarr");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "movie.mkv"), "x");
        TortugarrService.EnsureCategoryFolder(Path.Combine(lib, ".incoming"), "radarr");
        TortugarrService.EnsureCategoryFolder(Path.Combine(lib, ".incoming"), "radarr");
        Assert.True(File.Exists(Path.Combine(folder, "movie.mkv")));
        Assert.True(File.Exists(Path.Combine(folder, ".keep")));
        Directory.Delete(lib, true);
    }

    [Fact]
    public void Plain_download_folders_and_missing_incoming_folders_are_left_alone()
    {
        var root = Path.Combine(Path.GetTempPath(), "tg-downloads-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        TortugarrService.EnsureCategoryFolder(root, "radarr");
        Assert.False(Directory.Exists(Path.Combine(root, "radarr")));
        TortugarrService.EnsureCategoryFolder(Path.Combine(root, ".incoming"), "radarr");
        Assert.False(Directory.Exists(Path.Combine(root, ".incoming")));
        Directory.Delete(root, true);
    }
}
