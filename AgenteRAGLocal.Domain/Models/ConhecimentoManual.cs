using System.ComponentModel.DataAnnotations;

namespace AgenteRAGLocal.Domain.Models;

public class ConhecimentoManual
{
    [Key]
    public int Id { get; set; }
    
    [Required]
    [MaxLength(255)]
    public string Titulo { get; set; } = string.Empty;
    
    [Required]
    public string ConteudoHtml { get; set; } = string.Empty;
    
    public DateTime DataCriacao { get; set; } = DateTime.Now;
    
    public bool Processado { get; set; }
}
