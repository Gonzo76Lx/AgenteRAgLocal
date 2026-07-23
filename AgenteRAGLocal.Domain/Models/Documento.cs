using System.ComponentModel.DataAnnotations;

namespace AgenteRAGLocal.Domain.Models;

public class Documento
{
    [Key]
    public int Id { get; set; }
    
    [Required]
    [MaxLength(255)]
    public string Titulo { get; set; } = string.Empty;
    
    [Required]
    [MaxLength(500)]
    public string CaminhoArquivo { get; set; } = string.Empty;
    
    [Required]
    [MaxLength(10)]
    public string Extensao { get; set; } = string.Empty;
    
    public DateTime DataUpload { get; set; } = DateTime.Now;
    
    public long TamanhoBytes { get; set; }
    
    public ulong? QdrantPointId { get; set; }
    
    public bool Processado { get; set; }
    
    public string? Resumo { get; set; }
}
