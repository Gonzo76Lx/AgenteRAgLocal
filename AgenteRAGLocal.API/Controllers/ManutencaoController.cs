using AgenteRAGLocal.Application.Interfaces;
using AgenteRAGLocal.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AgenteRAGLocal.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ManutencaoController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly IRagService _ragService;

    public ManutencaoController(AppDbContext context, IRagService ragService)
    {
        _context = context;
        _ragService = ragService;
    }

    [HttpDelete("qdrant-total")]
    public async Task<IActionResult> EspurgarQdrantTotal()
    {
        await _ragService.EspurgarQdrantTotalAsync();
        return Ok(new { message = "Qdrant espurgado com sucesso." });
    }

    [HttpDelete("sql-total")]
    public async Task<IActionResult> EspurgarSqlTotal()
    {
        var documentos = await _context.Documentos.ToListAsync();
        foreach (var doc in documentos)
        {
            if (!string.IsNullOrWhiteSpace(doc.CaminhoArquivo) && System.IO.File.Exists(doc.CaminhoArquivo))
            {
                System.IO.File.Delete(doc.CaminhoArquivo);
            }
        }

        _context.Documentos.RemoveRange(documentos);

        var conhecimentos = await _context.ConhecimentosManuais.ToListAsync();
        _context.ConhecimentosManuais.RemoveRange(conhecimentos);

        await _context.SaveChangesAsync();

        return Ok(new { message = "SQL Server espurgado com sucesso." });
    }
}
