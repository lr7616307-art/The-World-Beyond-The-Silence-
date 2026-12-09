namespace Libation.Mobile.Archives;

/// <summary>Base type so callers can show one friendly message per archive problem.</summary>
public class ArchiveException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class ArchivePasswordRequiredException()
    : ArchiveException("This archive is password protected. Password-protected archives are not supported.");

public sealed class ArchiveCorruptException(Exception? inner = null)
    : ArchiveException("The archive is damaged or in an unsupported format.", inner);

public sealed class ArchiveUnsafeEntryException(string entry)
    : ArchiveException("The archive contains an unsafe file path and was rejected: " + entry);

public sealed class ArchiveTooLargeException(string message) : ArchiveException(message);
