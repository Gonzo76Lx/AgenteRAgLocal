using AgenteRAGLocal.Infrastructure.Data;
using AgenteRAGLocal.Domain.Models;
using AgenteRAGLocal.Application.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgenteRAGLocal.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class DocumentosController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IWebHostEnvironment _env;

    public DocumentosController(AppDbContext context, IServiceScopeFactory scopeFactory, IWebHostEnvironment env)
    {
        _context = context;
        _scopeFactory = scopeFactory;
        _env = env;
    }

    [HttpGet]
    public async Task<IActionResult> Listar() => Ok(await _context.Documentos.ToListAsync());

    [HttpPost("upload")]
    public async Task<IActionResult> Upload(IFormFile file)
    {
        if (file == null || file.Length == 0) return BadRequest("Ficheiro inválido.");

        var uploadsFolder = Path.Combine(_env.ContentRootPath, "Uploads");
        if (!Directory.Exists(uploadsFolder)) Directory.CreateDirectory(uploadsFolder);

        var filePath = Path.Combine(uploadsFolder, file.FileName);
        using (var stream = new FileStream(filePath, FileMode.Create))
        {
            await file.CopyToAsync(stream);
        }

        var documento = new Documento
        {
            Titulo = file.FileName,
            CaminhoArquivo = filePath,
            Extensao = Path.GetExtension(file.FileName),
            TamanhoBytes = file.Length,
            Processado = false,
            Resumo = "Processamento iniciado."
        };

        _context.Documentos.Add(documento);
        await _context.SaveChangesAsync();

        Console.WriteLine($"[DEBUG_LOG][CONTROLLER] Iniciando tarefa background para documento {documento.Id}");
        _ = Task.Run(async () =>
        {
            using var scope = _scopeFactory.CreateScope();
            var ragService = scope.ServiceProvider.GetRequiredService<IRagService>();
            await ragService.ProcessarDocumentoAsync(documento.Id, filePath);
        });

        return Ok(new { message = "Documento enviado e em processamento.", id = documento.Id });
    }

    [HttpPost("{id}/reprocessar")]
    public async Task<IActionResult> Reprocessar(int id)
    {
        var doc = await _context.Documentos.FindAsync(id);
        if (doc == null) return NotFound();

        using (var scope = _scopeFactory.CreateScope())
        {
            var ragService = scope.ServiceProvider.GetRequiredService<IRagService>();
            await ragService.RemoverVetoresDocumentoAsync(doc.Id);
        }

        doc.Processado = false;
        doc.QdrantPointId = null;
        doc.Resumo = "Reprocessamento iniciado.";
        await _context.SaveChangesAsync();

        Console.WriteLine($"[DEBUG_LOG][CONTROLLER] Iniciando tarefa background para reprocessar documento {doc.Id}");
        _ = Task.Run(async () =>
        {
            using var scope = _scopeFactory.CreateScope();
            var ragService = scope.ServiceProvider.GetRequiredService<IRagService>();
            await ragService.ProcessarDocumentoAsync(doc.Id, doc.CaminhoArquivo);
        });

        return Accepted(new { message = "Reprocessamento iniciado.", id = doc.Id });
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Eliminar(int id)
    {
        var doc = await _context.Documentos.FindAsync(id);
        if (doc == null) return NotFound();

        using (var scope = _scopeFactory.CreateScope())
        {
            var ragService = scope.ServiceProvider.GetRequiredService<IRagService>();
            await ragService.RemoverVetoresDocumentoAsync(doc.Id);
        }

        if (!string.IsNullOrWhiteSpace(doc.CaminhoArquivo) && System.IO.File.Exists(doc.CaminhoArquivo))
        {
            System.IO.File.Delete(doc.CaminhoArquivo);
        }

        _context.Documentos.Remove(doc);
        await _context.SaveChangesAsync();

        return Ok(new { message = "Documento removido do SQL Server, ficheiro local e Qdrant." });
    }
}
