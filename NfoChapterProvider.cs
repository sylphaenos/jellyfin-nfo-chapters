using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NfoChapters;

// Jellyfin picks providers by the exact item type, so each video type needs its own small class.
public class EpisodeNfoChapterProvider(IChapterManager c, IPathManager p, ILibraryManager lm, IApplicationPaths ap, ILogger<EpisodeNfoChapterProvider> l) : NfoChapterProvider<Episode>(c, p, lm, ap, l);

public class MovieNfoChapterProvider(IChapterManager c, IPathManager p, ILibraryManager lm, IApplicationPaths ap, ILogger<MovieNfoChapterProvider> l) : NfoChapterProvider<Movie>(c, p, lm, ap, l);

public class MusicVideoNfoChapterProvider(IChapterManager c, IPathManager p, ILibraryManager lm, IApplicationPaths ap, ILogger<MusicVideoNfoChapterProvider> l) : NfoChapterProvider<MusicVideo>(c, p, lm, ap, l);

/// <summary>Home videos and other plain videos (for example in "Mixed" libraries).</summary>
public class VideoNfoChapterProvider(IChapterManager c, IPathManager p, ILibraryManager lm, IApplicationPaths ap, ILogger<VideoNfoChapterProvider> l) : NfoChapterProvider<Video>(c, p, lm, ap, l);

/// <summary>
/// Reads <chapters> from the video's .nfo and saves them as chapters.
/// IRemoteMetadataProvider is only a marker: it adds an on/off checkbox under
/// "Metadata downloaders" in each library's settings. Nothing is downloaded.
/// </summary>
public abstract class NfoChapterProvider<T> : ICustomMetadataProvider<T>, IRemoteMetadataProvider
    where T : Video
{
    // Far longer than any real video. Larger values are treated as invalid.
    private static readonly double MaxSeconds = TimeSpan.FromDays(365).TotalSeconds;

    private readonly IChapterManager _chapterManager;
    private readonly IPathManager _pathManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IApplicationPaths _appPaths;
    private readonly ILogger _logger;

    protected NfoChapterProvider(IChapterManager chapterManager, IPathManager pathManager, ILibraryManager libraryManager, IApplicationPaths appPaths, ILogger logger)
    {
        _chapterManager = chapterManager;
        _pathManager = pathManager;
        _libraryManager = libraryManager;
        _appPaths = appPaths;
        _logger = logger;
    }

    public string Name => "NFO Chapters";

    public Task<ItemUpdateType> FetchAsync(T item, MetadataRefreshOptions options, CancellationToken cancellationToken)
    {
        try
        {
            var nfoPath = FindNfo(item);
            if (nfoPath is null)
            {
                _logger.LogDebug("NFO chapters: no NFO found for {Path}", item.Path);
                return Task.FromResult(ItemUpdateType.None);
            }

            var root = LoadRoot(nfoPath);
            var chapters = ReadChapters(root, nfoPath);
            if (chapters.Count == 0)
            {
                _logger.LogDebug("NFO chapters: no chapters found in {Nfo}", nfoPath);
                return Task.FromResult(ItemUpdateType.None);
            }

            // Jellyfin drops all chapters when the video has no runtime. Videos only get a runtime
            // from ffprobe, and .strm files are not probed, so take it from the NFO.
            var runtimeChanged = false;
            if (item.RunTimeTicks is null or 0)
            {
                var runtime = ReadRuntimeTicks(root);
                if (runtime is not null)
                {
                    item.RunTimeTicks = runtime;
                    runtimeChanged = true;
                }
            }

            var allowedFolders = GetAllowedFolders(item, nfoPath);
            var images = 0;
            foreach (var chapter in chapters)
            {
                if (SetImage(item, chapter, allowedFolders))
                {
                    images++;
                }
            }

            if (!runtimeChanged && SameChapters(_chapterManager.GetChapters(item.Id), chapters))
            {
                _logger.LogDebug("NFO chapters: {Name}: no change", item.Name);
                return Task.FromResult(ItemUpdateType.None);
            }

            _chapterManager.SaveChapters(item, chapters);
            // Jellyfin drops chapters that start after the video runtime, so log what it really kept.
            var kept = _chapterManager.GetChapters(item.Id).Count;
            _logger.LogInformation(
                "NFO chapters: {Name}: NFO has {Count} ({Images} with image), Jellyfin kept {Kept}, runtime ticks {Runtime}",
                item.Name,
                chapters.Count,
                images,
                kept,
                item.RunTimeTicks);
            return Task.FromResult(ItemUpdateType.MetadataImport);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not read NFO chapters for {Path}", item.Path);
            return Task.FromResult(ItemUpdateType.None);
        }
    }

    /// <summary>
    /// Copies the chapter image from the NFO into Jellyfin's own chapter image folder.
    /// Jellyfin's "Extract Chapter Images" task clears any image that isn't at that exact path,
    /// so we can't just make it use the original file.
    /// </summary>
    private bool SetImage(T item, ChapterInfo chapter, IReadOnlyList<string> allowedFolders)
    {
        var source = chapter.ImagePath;
        chapter.ImagePath = null;

        try
        {
            var target = _pathManager.GetChapterImagePath(item, chapter.StartPositionTicks);
            var existing = new FileInfo(target);

            if (!IsAllowedImage(source, allowedFolders))
            {
                // Remove a symlink from an earlier run, so Jellyfin doesn't keep using an old image.
                // Real files (for example frames that Jellyfin extracted) are kept.
                if (existing.LinkTarget != null)
                {
                    existing.Delete();
                }

                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var sourceInfo = new FileInfo(source!);

            // A symlink, so the image isn't stored twice. Skip if the right link
            // (or an up-to-date copy, see below) is already there.
            if (existing.LinkTarget != source && !IsSameCopy(existing, sourceInfo))
            {
                if (existing.Exists || existing.LinkTarget != null)
                {
                    existing.Delete();
                }

                try
                {
                    File.CreateSymbolicLink(target, source!);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // For example Windows without permission to make symlinks.
                    _logger.LogWarning("NFO chapters: could not make symlink, copying {Image}", source);
                    File.Copy(source!, target, true);
                    // Same time as the source, so IsSameCopy can find this copy next time.
                    File.SetLastWriteTimeUtc(target, sourceInfo.LastWriteTimeUtc);
                }
            }

            chapter.ImagePath = target;
            chapter.ImageDateModified = sourceInfo.LastWriteTimeUtc;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "NFO chapters: could not copy image {Image}", source);
            return false;
        }
    }

    /// <summary>
    /// True if <paramref name="existing"/> is a plain file (not a symlink) with the same size and
    /// last write time as <paramref name="source"/>: a copy made by an earlier run.
    /// </summary>
    private static bool IsSameCopy(FileInfo existing, FileInfo source)
    {
        return existing.LinkTarget == null
            && existing.Exists
            && existing.Length == source.Length
            && existing.LastWriteTimeUtc == source.LastWriteTimeUtc;
    }

    /// <summary>
    /// Only JPG files inside the NFO folder, the library folders or Jellyfin's data folder are used.
    /// This stops an NFO from making Jellyfin serve any other file on the server.
    /// </summary>
    private bool IsAllowedImage(string? source, IReadOnlyList<string> allowedFolders)
    {
        if (string.IsNullOrEmpty(source))
        {
            return false;
        }

        var extension = Path.GetExtension(source);
        if (!extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            && !extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("NFO chapters: image is not a JPG file: {Image}", source);
            return false;
        }

        if (!allowedFolders.Any(folder => IsInFolder(source, folder)))
        {
            _logger.LogWarning("NFO chapters: image is not in the NFO folder, a library folder or Jellyfin's data folder: {Image}", source);
            return false;
        }

        if (!File.Exists(source))
        {
            _logger.LogWarning("NFO chapters: image not found: {Image}", source);
            return false;
        }

        return true;
    }

    /// <summary>
    /// The NFO folder, the library's folders, and Jellyfin's data folder (see <see cref="GetJellyfinDataFolder"/>).
    /// </summary>
    private List<string> GetAllowedFolders(T item, string nfoPath)
    {
        var folders = new List<string> { GetJellyfinDataFolder() };
        var nfoFolder = Path.GetDirectoryName(nfoPath);
        if (!string.IsNullOrEmpty(nfoFolder))
        {
            folders.Add(nfoFolder);
        }

        try
        {
            foreach (var libraryFolder in _libraryManager.GetCollectionFolders(item))
            {
                folders.AddRange(libraryFolder.PhysicalLocations);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "NFO chapters: could not get library folders for {Path}", item.Path);
        }

        return folders;
    }

    /// <summary>
    /// Jellyfin's program data folder, but only if the config folder is not inside it (so config
    /// files are never allowed). Otherwise its "data" subfolder. In Docker this is /config/data:
    /// official image: program data /config, config /config/config, so use /config/data.
    /// linuxserver image: program data /config/data, config /config, so use /config/data.
    /// </summary>
    private string GetJellyfinDataFolder()
    {
        var configFolder = Path.GetFullPath(_appPaths.ConfigurationDirectoryPath) + Path.DirectorySeparatorChar;
        return IsInFolder(configFolder, _appPaths.ProgramDataPath) ? _appPaths.DataPath : _appPaths.ProgramDataPath;
    }

    /// <summary>True if the full path <paramref name="path"/> is inside <paramref name="folder"/>.</summary>
    private static bool IsInFolder(string path, string folder)
    {
        if (string.IsNullOrEmpty(folder))
        {
            return false;
        }

        var fullFolder = Path.GetFullPath(folder);
        if (!Path.EndsInDirectorySeparator(fullFolder))
        {
            fullFolder += Path.DirectorySeparatorChar;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.StartsWith(fullFolder, comparison);
    }

    private static bool SameChapters(IReadOnlyList<ChapterInfo> saved, List<ChapterInfo> chapters)
    {
        return saved.Count == chapters.Count
            && saved.Zip(chapters).All(pair =>
                pair.First.StartPositionTicks == pair.Second.StartPositionTicks
                && pair.First.Name == pair.Second.Name
                && pair.First.ImagePath == pair.Second.ImagePath
                && (pair.Second.ImagePath is null || pair.First.ImageDateModified == pair.Second.ImageDateModified));
    }

    /// <summary>
    /// "<video file>.nfo", or for movies also "movie.nfo" in the same folder.
    /// </summary>
    private static string? FindNfo(T item)
    {
        if (string.IsNullOrEmpty(item.Path))
        {
            return null;
        }

        // DVD and Blu-ray folders: the path is a folder, so "<path>.nfo" makes no sense.
        if (!Directory.Exists(item.Path))
        {
            var nfo = Path.ChangeExtension(item.Path, ".nfo");
            if (File.Exists(nfo))
            {
                return nfo;
            }
        }

        if (item is Movie)
        {
            var nfo = Path.Combine(item.ContainingFolderPath, "movie.nfo");
            if (File.Exists(nfo))
            {
                return nfo;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads only the root element. Some NFO files (for example from Kodi) have a URL after
    /// the XML, which would make a normal XML load fail.
    /// </summary>
    private static XElement LoadRoot(string nfoPath)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore };
        using var reader = XmlReader.Create(nfoPath, settings);
        reader.MoveToContent();
        // ReadSubtree stops at the end of the root element, so the text after it is never read.
        using var rootReader = reader.ReadSubtree();
        return XElement.Load(rootReader);
    }

    /// <summary>
    /// A number of seconds (or minutes, with <paramref name="secondsPerUnit"/> = 60) to ticks.
    /// False for text that is not a number, or is negative, NaN or too large.
    /// </summary>
    private static bool TryParseTicks(string? text, double secondsPerUnit, out long ticks)
    {
        ticks = 0;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return false;
        }

        var seconds = value * secondsPerUnit;
        if (!double.IsFinite(seconds) || seconds < 0 || seconds > MaxSeconds)
        {
            return false;
        }

        ticks = TimeSpan.FromSeconds(seconds).Ticks;
        return true;
    }

    /// <summary>
    /// Runtime from fileinfo/streamdetails/video/durationinseconds, or else from runtime (minutes).
    /// </summary>
    private static long? ReadRuntimeTicks(XElement root)
    {
        var seconds = (string?)root.Descendants("durationinseconds").FirstOrDefault();
        if (TryParseTicks(seconds, 1, out var ticks) && ticks > 0)
        {
            return ticks;
        }

        var minutes = (string?)root.Element("runtime");
        if (TryParseTicks(minutes, 60, out ticks) && ticks > 0)
        {
            return ticks;
        }

        return null;
    }

    private static List<ChapterInfo> ReadChapters(XElement root, string nfoPath)
    {
        var nfoFolder = Path.GetDirectoryName(nfoPath) ?? string.Empty;
        var result = new List<ChapterInfo>();

        foreach (var node in root.DescendantsAndSelf("chapter"))
        {
            var title = (string?)node.Attribute("title") ?? (string?)node.Attribute("name");
            var start = (string?)node.Attribute("start");

            // "start" is in seconds
            if (string.IsNullOrWhiteSpace(title) || !TryParseTicks(start, 1, out var startTicks))
            {
                continue;
            }

            // Optional image path as the element text. A relative path is relative to the NFO folder.
            // GetFullPath also removes "..", so the folder check in IsAllowedImage can't be tricked.
            string? image = node.Value.Trim();
            image = image.Length == 0 ? null : Path.GetFullPath(Path.Combine(nfoFolder, image));

            result.Add(new ChapterInfo
            {
                Name = title.Trim(),
                StartPositionTicks = startTicks,
                ImagePath = image // source path for now; SetImage replaces it
            });
        }

        return result.OrderBy(c => c.StartPositionTicks).ToList();
    }
}
