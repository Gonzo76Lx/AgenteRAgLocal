using Microsoft.EntityFrameworkCore;
using AgenteRAGLocal.Domain.Models;

namespace AgenteRAGLocal.Infrastructure.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<Documento> Documentos { get; set; }
    public DbSet<ConhecimentoManual> ConhecimentosManuais { get; set; }
}
