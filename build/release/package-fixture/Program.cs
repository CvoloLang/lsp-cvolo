using System.Buffers.Binary;
using System.Text.Json;
using Cvolo.Core.Packages;
using Cvolo.Packaging;
using NSec.Cryptography;

// A portable source-only package deliberately exercises the real archive reader,
// signature verification and source fallback without requiring an LLVM toolchain.
// The producer's native dependencies are never copied to the server under test.
if (args.Length != 1)
    throw new ArgumentException("Expected a dedicated feed output directory.");

var feed = Directory.CreateDirectory(Path.GetFullPath(args[0])).FullName;
var packageId = "CvoloParity." + Guid.NewGuid().ToString("N");
const string Version = "1.0.0";
var sourceRoot = Directory.CreateTempSubdirectory("cvolo-parity-source-");
try
{
    string apiPath = Path.Combine(sourceRoot.FullName, "Api.cvl");
    string supportPath = Path.Combine(sourceRoot.FullName, "Support.cvl");
    File.WriteAllText(apiPath, """
        namespace ParityPackage;

        public int PackageValue(int value)
        {
            return PackageSupport(value);
        }

        """.ReplaceLineEndings("\n") + "\n");
    File.WriteAllText(supportPath, """
        namespace ParityPackage;

        public int PackageSupport(int value)
        {
            return value + 1;
        }

        """.ReplaceLineEndings("\n") + "\n");

    var manifest = JsonSerializer.SerializeToUtf8Bytes(new
    {
        Format = "cvlib.slice-manifest.v1",
        PackageId = packageId,
        Version,
        Dependencies = Array.Empty<PackageReference>(),
        Slices = new[] { new CvlSliceEntry(TargetTriple.HostTriple(), new(0, 0), new(0, 0)) }
    });
    var sector = new byte[manifest.Length + 6];
    BinaryPrimitives.WriteUInt32LittleEndian(sector, (uint)manifest.Length);
    manifest.CopyTo(sector, 4);
    "{}"u8.CopyTo(sector.AsSpan(4 + manifest.Length));

    string archivePath = Path.Combine(feed, $"{packageId}.{Version}.cvlib");
    var writer = new CvlArchiveWriter();
    writer.SetSector(1, sector);
    writer.SetSourceBuffer(PackageSourceBundle.Build([apiPath, supportPath], sourceRoot.FullName));
    using var key = Key.Create(SignatureAlgorithm.Ed25519);
    writer.Write(archivePath, key);

    // Verify the producer output independently of the installed server.
    using var archive = CvlArchiveReader.Read(archivePath);
    var metadata = PackageMetadata.Read(archive);
    if (archive.IsUnsigned || metadata.PackageId != packageId || metadata.Version != Version)
        throw new InvalidDataException("Package identity or signature verification failed.");

    File.WriteAllText(Path.Combine(feed, "fixture.json"), JsonSerializer.Serialize(new
    {
        PackageId = packageId,
        Version,
        Archive = Path.GetFileName(archivePath)
    }));
    Console.WriteLine($"[package-fixture] verified {packageId}@{Version} ({TargetTriple.HostTriple()})");
}
finally
{
    sourceRoot.Delete(recursive: true);
}
