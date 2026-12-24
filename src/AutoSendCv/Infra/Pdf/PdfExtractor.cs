using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace AutoSendCv.Infra.Pdf;

public static class PdfExtractor
{
    /// <summary>
    /// Tira o prefixo "data:application/pdf;base64," que o FileReader do navegador manda e os
    /// espaços/quebras de linha, deixando só o payload.
    /// </summary>
    public static string NormalizeBase64(string s) =>
        string.Concat(s[(s.IndexOf(',') + 1)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Texto de um PDF; text/* e octet-stream voltam decodificados, sem parse.</summary>
    public static string ExtractTextFromBase64(string base64, string mimeType)
    {
        var bytes = Convert.FromBase64String(NormalizeBase64(base64));
        if (mimeType.Contains("text/") || mimeType == "application/octet-stream")
            return Encoding.UTF8.GetString(bytes);

        using var document = PdfDocument.Open(bytes);
        var text = new StringBuilder();
        for (var i = 1; i <= document.NumberOfPages; i++)
        {
            try
            {
                text.Append(ContentOrderTextExtractor.GetText(document.GetPage(i))).Append('\n');
            }
            catch (Exception e)
            {
                // Uma página ilegível não invalida o resto do currículo.
                Log.Print($"[Pdf] Página {i} ignorada: {e.Message}");
            }
        }
        return text.ToString();
    }

    /// <summary>
    /// As imagens das páginas em PNG base64. Serve ao OCR de PDFs sem camada de texto (currículo exportado
    /// do Canva como imagem), para provedores que leem imagem mas não PDF.
    /// </summary>
    // shortcut: JPEG embutido (DCTDecode) dá erro, como na versão em Go; mandar os bytes crus se aparecer currículo assim.
    public static List<string> PageImages(string base64)
    {
        using var document = PdfDocument.Open(Convert.FromBase64String(NormalizeBase64(base64)));
        var images = new List<string>();
        for (var i = 1; i <= document.NumberOfPages; i++)
        {
            foreach (var image in document.GetPage(i).GetImages())
            {
                if (!image.TryGetPng(out var png))
                    throw new InvalidDataException($"página {i}: formato de imagem não suportado");
                images.Add(Convert.ToBase64String(png));
            }
        }
        return images.Count > 0 ? images : throw new InvalidDataException("PDF não tem texto nem imagens");
    }
}
