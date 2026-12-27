using Luma.Core.Models;

namespace Luma.Core.Interfaces;

/// <summary>Changes the picture on the operating system's lock screen. Provided by the UI layer.</summary>
public interface ILockScreenApplier
{
    bool IsSupported { get; }

    /// <summary>Sets an image that already exists on disk. Must never throw for expected failures.</summary>
    Task<ApplyResult> ApplyAsync(string filePath, CancellationToken cancellationToken = default);
}
