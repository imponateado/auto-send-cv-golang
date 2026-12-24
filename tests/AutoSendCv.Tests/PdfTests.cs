using System.IO.Compression;
using System.Text;
using AutoSendCv.Infra.Pdf;

namespace AutoSendCv.Tests;

public class PdfTests
{
    private static byte[] BuildPdf(string resources, string content, byte[]? image = null, string imageDict = "")
    {
        var latin = Encoding.Latin1;
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 800] /Resources << {resources} >> /Contents 5 0 R >>",
            $"<< {imageDict} /Length {image?.Length ?? 0} >>\nstream\n{latin.GetString(image ?? [])}\nendstream",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
        ];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) pdf.Append($"{offset:D10} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return latin.GetBytes(pdf.ToString());
    }

    /// <summary>Uma página cujo único conteúdo é uma imagem RGB, como o Canva exporta currículos "achatados".</summary>
    private static string ImageOnlyPdf(int w, int h, string filter = "/FlateDecode")
    {
        using var pixels = new MemoryStream();
        using (var zlib = new ZLibStream(pixels, CompressionMode.Compress, leaveOpen: true))
            for (var i = 0; i < w * h; i++) zlib.Write([0x20, 0x40, 0x80]);
        return Convert.ToBase64String(BuildPdf("/XObject << /Im1 4 0 R >>", $"q {w} 0 0 {h} 0 0 cm /Im1 Do Q", pixels.ToArray(),
            $"/Type /XObject /Subtype /Image /Width {w} /Height {h} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter {filter}"));
    }

    [Fact]
    public void Extracts_text_with_word_and_line_breaks()
    {
        var pdf = Convert.ToBase64String(BuildPdf("/Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >>",
            "BT /F1 12 Tf 72 700 Td (Fulano de Tal) Tj 0 -30 Td (Desenvolvedor Go) Tj ET"));
        var text = PdfExtractor.ExtractTextFromBase64("data:application/pdf;base64," + pdf, "application/pdf");
        Assert.Equal(["Fulano de Tal", "Desenvolvedor Go"], text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    [Fact]
    public void Plain_text_is_returned_as_is() =>
        Assert.Equal("olá", PdfExtractor.ExtractTextFromBase64(Convert.ToBase64String("olá"u8), "text/plain"));

    [Fact]
    public void Page_images_come_as_png()
    {
        var pdf = ImageOnlyPdf(40, 30);
        Assert.True(string.IsNullOrWhiteSpace(PdfExtractor.ExtractTextFromBase64(pdf, "application/pdf")));

        var (base64, mime) = Assert.Single(PdfExtractor.PageImages(pdf));
        var png = Convert.FromBase64String(base64);
        Assert.Equal("image/png", mime);
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], png[..4]);
        Assert.Equal((40, 30), (png[19], png[23])); // largura e altura no IHDR
    }

    // Currículo escaneado: o JPEG sai do PDF como está.
    [Fact]
    public void Embedded_jpeg_is_kept_as_is()
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 0xFF, 0xD9];
        var pdf = Convert.ToBase64String(BuildPdf("/XObject << /Im1 4 0 R >>", "q 4 0 0 4 0 0 cm /Im1 Do Q", jpeg,
            "/Type /XObject /Subtype /Image /Width 4 /Height 4 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode"));
        Assert.Equal((Convert.ToBase64String(jpeg), "image/jpeg"), Assert.Single(PdfExtractor.PageImages(pdf)));
    }

    [Fact]
    public void Unsupported_image_is_an_error() =>
        Assert.ThrowsAny<Exception>(() => PdfExtractor.PageImages(ImageOnlyPdf(4, 4, "/DCTDecode")));
}
