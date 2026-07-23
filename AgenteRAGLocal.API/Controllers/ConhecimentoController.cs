using AgenteRAGLocal.Infrastructure.Data;
using AgenteRAGLocal.Domain.Models;
using AgenteRAGLocal.Application.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgenteRAGLocal.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ConhecimentoController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly IServiceScopeFactory _scopeFactory;

    public ConhecimentoController(AppDbContext context, IServiceScopeFactory scopeFactory)
    {
        _context = context;
        _scopeFactory = scopeFactory;
    }

    [HttpGet]
    public async Task<IActionResult> Listar() => Ok(await _context.ConhecimentosManuais.ToListAsync());

    [HttpPost]
    public async Task<IActionResult> Criar([FromBody] ConhecimentoManual manual)
    {
        if (manual == null) return BadRequest("Dados inválidos.");

        manual.DataCriacao = DateTime.Now;
        manual.Processado = false;

        _context.ConhecimentosManuais.Add(manual);
        await _context.SaveChangesAsync();

        // Processamento em background com scope própria
        _ = Task.Run(async () =>
        {
            using var scope = _scopeFactory.CreateScope();
            var ragService = scope.ServiceProvider.GetRequiredService<IRagService>();
            await ragService.ProcessarConhecimentoManualAsync(manual.Id);
        });

        return Ok(new { message = "Conhecimento manual guardado e em processamento.", id = manual.Id });
    }

    [HttpPost("{id}/reprocessar")]
    public async Task<IActionResult> Reprocessar(int id)
    {
        var manual = await _context.ConhecimentosManuais.FindAsync(id);
        if (manual == null) return NotFound();

        using (var scope = _scopeFactory.CreateScope())
        {
            var ragService = scope.ServiceProvider.GetRequiredService<IRagService>();
            await ragService.RemoverVetoresConhecimentoManualAsync(manual.Id);
        }

        manual.Processado = false;
        await _context.SaveChangesAsync();

        _ = Task.Run(async () =>
        {
            using var scope = _scopeFactory.CreateScope();
            var ragService = scope.ServiceProvider.GetRequiredService<IRagService>();
            await ragService.ProcessarConhecimentoManualAsync(id);
        });

        return Accepted(new { message = "Reprocessamento iniciado.", id });
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Eliminar(int id)
    {
        var manual = await _context.ConhecimentosManuais.FindAsync(id);
        if (manual == null) return NotFound();

        using (var scope = _scopeFactory.CreateScope())
        {
            var ragService = scope.ServiceProvider.GetRequiredService<IRagService>();
            await ragService.RemoverVetoresConhecimentoManualAsync(manual.Id);
        }

        _context.ConhecimentosManuais.Remove(manual);
        await _context.SaveChangesAsync();
        
        return Ok(new { message = "Conhecimento manual removido do SQL Server e Qdrant." });
    }
}
