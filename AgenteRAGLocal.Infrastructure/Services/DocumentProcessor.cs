using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using UglyToad.PdfPig;

namespace AgenteRAGLocal.Infrastructure.Services;

public class DocumentProcessor
{
    public string ExtractText(string filePath)
    {
        var extension = Path.GetExtension(filePath).ToLower();
        var rawText = extension switch
        {
            ".pdf" => ExtractFromPdf(filePath),
            ".docx" => ExtractFromDocx(filePath),
            _ => throw new NotSupportedException($"Extensão {extension} não suportada.")
        };

        return NormalizeExtractedText(rawText);
    }

    private string ExtractFromPdf(string filePath)
    {
        var sb = new StringBuilder();
        using (var pdf = PdfDocument.Open(filePath))
        {
            foreach (var page in pdf.GetPages())
            {
                var words = page.GetWords().ToList();
                if (!words.Any())
                {
                    sb.AppendLine(page.Text);
                    continue;
                }

                var wordsByLine = new List<List<UglyToad.PdfPig.Content.Word>>();
                var sortedByY = words.OrderByDescending(w => w.BoundingBox.Bottom).ToList();

                if (sortedByY.Count > 0)
                {
                    const double tolerance = 5.0;
                    var currentGroup = new List<UglyToad.PdfPig.Content.Word> { sortedByY[0] };
                    wordsByLine.Add(currentGroup);
                    var currentY = sortedByY[0].BoundingBox.Bottom;

                    for (int i = 1; i < sortedByY.Count; i++)
                    {
                        var word = sortedByY[i];
                        if (Math.Abs(word.BoundingBox.Bottom - currentY) <= tolerance)
                        {
                            currentGroup.Add(word);
                        }
                        else
                        {
                            currentGroup = new List<UglyToad.PdfPig.Content.Word> { word };
                            wordsByLine.Add(currentGroup);
                            currentY = word.BoundingBox.Bottom;
                        }
                    }

                    foreach (var lineWords in wordsByLine)
                    {
                        var sortedLine = lineWords.OrderBy(w => w.BoundingBox.Left).ToList();
                        var lineText = new List<string>();
                        double? lastWordRight = null;

                        foreach (var word in sortedLine)
                        {
                            if (lastWordRight.HasValue && (word.BoundingBox.Left - lastWordRight.Value) > (word.BoundingBox.Height * 2.0))
                            {
                                lineText.Add("|");
                            }
                            lineText.Add(word.Text);
                            lastWordRight = word.BoundingBox.Right;
                        }
                        sb.AppendLine(string.Join(" ", lineText));
                    }
                }
            }
        }
        return sb.ToString();
    }

    private string ExtractFromDocx(string filePath)
    {
        using var doc = WordprocessingDocument.Open(filePath, false);
        return doc.MainDocumentPart?.Document?.Body?.InnerText ?? string.Empty;
    }

    private static string NormalizeExtractedText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        // Corrige "label:valor", "NomeCliente", "ID5050", "Rua50"
        var normalized = text
            .Replace('\u00A0', ' ')
            .Replace("\r\n", "\n")
            .Replace('\r', '\n');

        normalized = Regex.Replace(normalized, @"(?<=[\p{L}])(?=\d)|(?<=\d)(?=[\p{L}])", " ");
        normalized = Regex.Replace(normalized, @"(?<=[\p{Ll}])(?=[\p{Lu}])", " ");
        normalized = Regex.Replace(normalized, @"(?<=[:;])(?=\S)", " ");

        var lines = normalized
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => Regex.Replace(l, @"\s+", " ").Trim())
            .Where(l => l.Length > 0);

        return string.Join('\n', lines);
    }

    public List<string> SplitIntoChunks(string text, int chunkSize = 1000, int overlap = 200)
    {
        var chunks = new List<string>();
        if (string.IsNullOrEmpty(text)) return chunks;

        for (int i = 0; i < text.Length; i += chunkSize - overlap)
        {
            if (i + chunkSize > text.Length)
            {
                chunks.Add(text.Substring(i));
                break;
            }
            chunks.Add(text.Substring(i, chunkSize));
        }
        return chunks;
    }

    public List<string> SplitIntoLineChunks(string text, int targetChars = 900, int overlapLines = 6)
    {
        var chunks = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return chunks;
        }

        var lines = text
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();

        if (lines.Count == 0)
        {
            return chunks;
        }

        var index = 0;
        while (index < lines.Count)
        {
            var sb = new StringBuilder();
            var end = index;

            while (end < lines.Count && sb.Length < targetChars)
            {
                if (sb.Length > 0)
                {
                    sb.Append('\n');
                }

                sb.Append(lines[end]);
                end++;
            }

            var chunk = sb.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(chunk))
            {
                chunks.Add(chunk);
            }

            if (end >= lines.Count)
            {
                break;
            }

            index = Math.Max(index + 1, end - overlapLines);
        }

        return chunks;
    }
}
