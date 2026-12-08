namespace SIQuester.ViewModel;

/// <summary>
/// Media file ready to be added to a package: compressed if it was larger than the SIGame limit.
/// </summary>
/// <param name="Path">File to add (the original or its compressed copy).</param>
/// <param name="Name">Name in the package (null: the file name). Keeps the original name when the file was compressed.</param>
public sealed record PreparedMediaFile(string Path, string? Name);
