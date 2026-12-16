using System.IO.Compression;
using System.Text;

namespace Ampelum.Tests.Retrieval.Fixtures;

/// <summary>PDF files that end a reader in one way or another: a stack that overflows, a heap that fills, a file with no pages.</summary>
internal static class HostilePdfs
{
    // The smallest file shape the PDF reader accepts: numbered objects, their offsets and a trailer.
    public static byte[] RawPdf(params byte[][] objects)
    {
        var file = new MemoryStream();
        void Write(string text) => file.Write(Encoding.ASCII.GetBytes(text));
        Write("%PDF-1.4\n");
        var offsets = new List<long>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(file.Position);
            Write($"{i + 1} 0 obj\n");
            file.Write(objects[i]);
            Write("\nendobj\n");
        }

        var table = file.Position;
        Write($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        offsets.ForEach(at => Write($"{at:D10} 00000 n \n"));
        Write($"trailer\n<</Size {objects.Length + 1}/Root 1 0 R>>\nstartxref\n{table}\n%%EOF");
        return file.ToArray();
    }

    public static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    public static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    public static byte[] NestedDictionaries(int depth) => RawPdf(
        Ascii("<</Type/Catalog/Pages 2 0 R>>"),
        Ascii("<</Type/Pages/Kids[3 0 R]/Count 1>>"),
        Ascii("<</Type/Page/Parent 2 0 R/MediaBox[0 0 600 800]/X " + Repeat("<</a ", depth) + "1" + Repeat(">>", depth) + ">>"));

    public static byte[] DeepPageTree(int depth) => RawPdf(
    [
        Ascii("<</Type/Catalog/Pages 2 0 R>>"),
        .. Enumerable.Range(0, depth).Select(i => Ascii($"<</Type/Pages/Kids[{i + 3} 0 R]/Count 1>>")),
        Ascii($"<</Type/Page/Parent {depth + 1} 0 R/MediaBox[0 0 600 800]>>"),
    ]);

    // One page whose content is that many megabytes of spaces, packed to a thousandth of it.
    public static byte[] PackedBlanks(int megabytes)
    {
        var packed = new MemoryStream();
        using (var zip = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true))
        {
            var blanks = Enumerable.Repeat((byte)' ', 1024 * 1024).ToArray();
            for (var i = 0; i < megabytes; i++)
            {
                zip.Write(blanks);
            }
        }

        return RawPdf(
            Ascii("<</Type/Catalog/Pages 2 0 R>>"),
            Ascii("<</Type/Pages/Kids[3 0 R]/Count 1>>"),
            Ascii("<</Type/Page/Parent 2 0 R/MediaBox[0 0 600 800]/Contents 4 0 R>>"),
            [.. Ascii($"<</Length {packed.Length}/Filter/FlateDecode>>stream\n"), .. packed.ToArray(), .. Ascii("\nendstream")]);
    }
}
