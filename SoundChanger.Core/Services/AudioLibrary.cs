using SoundChanger.Core.Models;
using SoundChanger.Core.Utils;

namespace SoundChanger.Core.Services;

/// <summary>
/// Thread-safe unified track list for a single workspace covering original uploads/downloads,
/// Studio effect renders, Cutter outputs, and cached MP3 download conversions.
/// </summary>
public sealed class AudioLibrary
{
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private static readonly StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;

    private readonly List<AudioFile> _tracks = [];
    private readonly Lock _sync = new();
    private readonly TimeProvider _timeProvider;
    private int _nextId;

    public AudioLibrary(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public event Action? Changed;

    public bool HasTracks
    {
        get
        {
            lock (_sync)
            {
                return _tracks.Any(static t => t.Kind != AudioFileKind.Converted);
            }
        }
    }

    public AudioFile? TryGetById(int id)
    {
        lock (_sync)
        {
            return _tracks.FirstOrDefault(x => x.Id == id);
        }
    }

    public AudioFile? FindOriginalByVideoId(string videoId)
    {
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return null;
        }

        lock (_sync)
        {
            return _tracks.FirstOrDefault(f =>
                f.Kind == AudioFileKind.Original
                && string.Equals(f.VideoId, videoId, StringComparison.Ordinal));
        }
    }

    internal AudioFile GetSource(AudioFile version)
    {
        lock (_sync)
        {
            return _tracks.FirstOrDefault(t => t.SourceId == version.SourceId
                && t.Kind != AudioFileKind.Converted && t.Edits.IsEmpty)
                ?? throw new UserFacingException("The original audio is no longer available for editing.");
        }
    }

    public AudioFile? FindConvertedFor(int parentId)
    {
        lock (_sync)
        {
            return _tracks.FirstOrDefault(f =>
                f.Kind == AudioFileKind.Converted
                && f.ParentId == parentId);
        }
    }

    /// <summary>
    /// Returns an immutable snapshot of user-facing tracks (all kinds except internal MP3 conversions).
    /// </summary>
    public IReadOnlyList<AudioFile> GetTracks()
    {
        lock (_sync)
        {
            return _tracks
                .Where(static t => t.Kind != AudioFileKind.Converted)
                .ToArray();
        }
    }

    /// <summary>
    /// Returns an immutable snapshot of tracks of a specific <see cref="AudioFileKind"/>.
    /// </summary>
    public IReadOnlyList<AudioFile> GetTracks(AudioFileKind kind)
    {
        lock (_sync)
        {
            return _tracks
                .Where(t => t.Kind == kind)
                .ToArray();
        }
    }

    /// <summary>
    /// Returns an immutable snapshot of all tracks in the library including internal conversions.
    /// </summary>
    public IReadOnlyList<AudioFile> Snapshot()
    {
        lock (_sync)
        {
            return [.. _tracks];
        }
    }

    public IReadOnlySet<string> GetReferencedPaths()
    {
        lock (_sync)
        {
            var paths = new HashSet<string>(PathComparer);
            foreach (var file in _tracks)
            {
                if (!string.IsNullOrWhiteSpace(file.FullPath))
                {
                    paths.Add(Path.GetFullPath(file.FullPath));
                    if (file.RetainedSourcePath is { } retained)
                    {
                        paths.Add(Path.GetFullPath(retained));
                    }
                }
            }

            return paths;
        }
    }

    public AudioFile Add(AudioFile track)
    {
        ArgumentNullException.ThrowIfNull(track);

        var added = false;
        AudioFile result;

        lock (_sync)
        {
            var existing = FindByPathLocked(track.FullPath);
            if (existing is not null)
            {
                return existing;
            }

            result = track with
            {
                Id = ++_nextId,
                SourceId = track.SourceId == Guid.Empty ? Guid.NewGuid() : track.SourceId,
                Cover = FitCoverLocked(track.Cover),
                CreatedAt = track.CreatedAt == default ? _timeProvider.GetUtcNow() : track.CreatedAt
            };
            _tracks.Add(result);
            added = true;
        }

        if (added)
        {
            RaiseChanged();
        }

        return result;
    }

    public int RemainingCoverBytes
    {
        get
        {
            lock (_sync)
            {
                return CoverArt.RemainingBudget(_tracks);
            }
        }
    }

    public CoverArt? FindCover(string id)
    {
        lock (_sync)
        {
            return _tracks.FirstOrDefault(t => t.Kind != AudioFileKind.Converted && t.Cover?.Id == id)?.Cover;
        }
    }

    // Recheck under the library lock for concurrent uploads and guest imports.
    private CoverArt? FitCoverLocked(CoverArt? cover)
    {
        if (cover is null || _tracks.Any(t => t.Cover == cover))
        {
            return cover;
        }

        return cover.Jpeg.Length <= CoverArt.RemainingBudget(_tracks) ? cover : null;
    }

    public IReadOnlyList<AudioFile> ImportRange(IEnumerable<AudioFile> tracks)
    {
        ArgumentNullException.ThrowIfNull(tracks);

        var importedList = tracks.Where(static t => t is not null).ToList();
        if (importedList.Count == 0)
        {
            return [];
        }

        var added = new List<AudioFile>(importedList.Count);
        var idMap = new Dictionary<int, int>();

        lock (_sync)
        {
            foreach (var track in importedList)
            {
                var existing = FindByPathLocked(track.FullPath);
                if (existing is not null)
                {
                    if (track.Id > 0)
                    {
                        idMap[track.Id] = existing.Id;
                    }

                    continue;
                }

                int? mappedParentId = track.ParentId is { } oldParentId && idMap.TryGetValue(oldParentId, out var newParentId)
                    ? newParentId
                    : null;

                var created = track with
                {
                    Id = ++_nextId,
                    SourceId = track.SourceId == Guid.Empty ? Guid.NewGuid() : track.SourceId,
                    ParentId = mappedParentId,
                    Cover = FitCoverLocked(track.Cover),
                    CreatedAt = track.CreatedAt == default ? _timeProvider.GetUtcNow() : track.CreatedAt
                };

                if (track.Id > 0)
                {
                    idMap[track.Id] = created.Id;
                }

                _tracks.Add(created);
                added.Add(created);
            }
        }

        if (added.Count > 0)
        {
            RaiseChanged();
        }

        return added;
    }

    // A child and its parent can arrive in different attempts after a partial guest adoption.
    internal void ResolveImportedParents(Dictionary<int, int> pending, IReadOnlyDictionary<int, int> importedIds)
    {
        if (pending.Count == 0)
        {
            return;
        }

        var changed = false;
        lock (_sync)
        {
            for (var i = 0; i < _tracks.Count; i++)
            {
                var track = _tracks[i];
                if (pending.TryGetValue(track.Id, out var oldParentId)
                    && importedIds.TryGetValue(oldParentId, out var parentId)
                    && _tracks.Any(t => t.Id == parentId))
                {
                    _tracks[i] = track with { ParentId = parentId };
                    pending.Remove(track.Id);
                    changed = true;
                }
            }
        }

        if (changed)
        {
            RaiseChanged();
        }
    }

    /// <summary>
    /// Removes the track with <paramref name="id"/> (and any <see cref="AudioFileKind.Converted"/>
    /// children whose <see cref="AudioFile.ParentId"/> matches it), invokes <paramref name="beforeNotify"/>
    /// with unreferenced file paths outside the lock so disk deletions complete before
    /// <see cref="Changed"/> listeners observe storage usage, and returns those paths.
    /// </summary>
    public IReadOnlyList<string> Remove(
        int id,
        Func<AudioFile, bool>? canRemove = null,
        Action<IReadOnlyList<string>>? beforeNotify = null)
    {
        List<string> pathsToDelete;

        lock (_sync)
        {
            var target = _tracks.FirstOrDefault(x => x.Id == id)
                         ?? throw new KeyNotFoundException($"Audio track with id {id} was not found.");

            if (canRemove is not null && !canRemove(target))
            {
                throw UserFacingException.TrackInUse();
            }

            if (target.Edits.IsEmpty && target.Kind != AudioFileKind.Converted
                && _tracks.Any(t => t.SourceId == target.SourceId && !t.Edits.IsEmpty && t.Kind != AudioFileKind.Converted))
            {
                throw new UserFacingException("Delete the edited versions first. They still need this original for further edits.");
            }

            var children = _tracks
                .Where(x => x.Kind == AudioFileKind.Converted && x.ParentId == target.Id)
                .ToList();

            if (canRemove is not null && children.Any(child => !canRemove(child)))
            {
                throw UserFacingException.TrackInUse();
            }

            _tracks.Remove(target);
            foreach (var child in children)
            {
                _tracks.Remove(child);
            }

            pathsToDelete = new List<string>(1 + children.Count);
            if (!string.IsNullOrWhiteSpace(target.FullPath) && !IsPathReferencedLocked(Path.GetFullPath(target.FullPath)))
            {
                pathsToDelete.Add(target.FullPath);
                if (target.RetainedSourcePath is { } retained)
                {
                    pathsToDelete.Add(retained);
                }
            }

            foreach (var child in children)
            {
                if (!string.IsNullOrWhiteSpace(child.FullPath) && !IsPathReferencedLocked(Path.GetFullPath(child.FullPath)))
                {
                    pathsToDelete.Add(child.FullPath);
                }
            }
        }

        beforeNotify?.Invoke(pathsToDelete);
        RaiseChanged();
        return pathsToDelete;
    }

    /// <summary>
    /// Removes a stale track whose backing file is missing on disk along with any
    /// converted MP3 children, running <paramref name="beforeNotify"/> before raising
    /// <see cref="Changed"/> when removed.
    /// </summary>
    public bool RemoveStale(int id, Action<IReadOnlyList<string>>? beforeNotify = null)
    {
        var childPaths = new List<string>();
        var removed = false;

        lock (_sync)
        {
            var target = _tracks.FirstOrDefault(x => x.Id == id);
            if (target is null)
            {
                return false;
            }

            var children = _tracks
                .Where(x => x.Kind == AudioFileKind.Converted && x.ParentId == target.Id)
                .ToList();

            _tracks.Remove(target);
            if (target.RetainedSourcePath is { } retained)
            {
                childPaths.Add(retained);
            }

            foreach (var child in children)
            {
                _tracks.Remove(child);
                if (!string.IsNullOrWhiteSpace(child.FullPath) && !IsPathReferencedLocked(Path.GetFullPath(child.FullPath)))
                {
                    childPaths.Add(child.FullPath);
                }
            }

            removed = true;
        }

        if (removed)
        {
            beforeNotify?.Invoke(childPaths);
            RaiseChanged();
        }

        return true;
    }

    private AudioFile? FindByPathLocked(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return null;
        }

        var normalized = Path.GetFullPath(fullPath);
        return _tracks.FirstOrDefault(f =>
            !string.IsNullOrWhiteSpace(f.FullPath)
            && string.Equals(Path.GetFullPath(f.FullPath), normalized, PathComparison));
    }

    private bool IsPathReferencedLocked(string normalizedFullPath) =>
        _tracks.Any(f =>
            !string.IsNullOrWhiteSpace(f.FullPath)
            && string.Equals(Path.GetFullPath(f.FullPath), normalizedFullPath, PathComparison));

    private void RaiseChanged() =>
        SafeEvents.Raise(Changed, "AudioLibrary.Changed");
}
