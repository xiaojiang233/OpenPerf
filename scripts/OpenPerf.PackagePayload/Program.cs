using System.Formats.Tar;
using System.IO.Compression;

if (args is not [var payloadDirectory, var portableZip, var installerPayload, var uninstaller, var installerUninstaller])
{
    Console.Error.WriteLine("Expected payload directory, portable ZIP, installer payload, uninstaller EXE, and compressed uninstaller paths.");
    return 2;
}

ZipFile.CreateFromDirectory(payloadDirectory, portableZip, CompressionLevel.SmallestSize, includeBaseDirectory: false);

// Quality 7 keeps release builds practical while taking advantage of Brotli across archive entries.
var brotli = new BrotliCompressionOptions { Quality = 7 };
using (FileStream output = File.Open(installerPayload, FileMode.CreateNew))
using (var compressed = new BrotliStream(output, brotli))
{
    TarFile.CreateFromDirectory(payloadDirectory, compressed, includeBaseDirectory: false);
}

using (FileStream input = File.OpenRead(uninstaller))
using (FileStream output = File.Open(installerUninstaller, FileMode.CreateNew))
using (var compressed = new BrotliStream(output, brotli))
{
    input.CopyTo(compressed);
}

return 0;
