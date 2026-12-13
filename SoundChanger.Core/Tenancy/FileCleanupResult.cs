namespace SoundChanger.Core.Tenancy;

public readonly record struct FileCleanupResult(int FilesRemoved, long BytesFreed);
