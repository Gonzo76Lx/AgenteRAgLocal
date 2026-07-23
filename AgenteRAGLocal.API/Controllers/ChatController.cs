using AgenteRAGLocal.Application.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace AgenteRAGLocal.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ChatController : ControllerBase
{
    private readonly IRagService _ragService;

    public ChatController(IRagService ragService)
    {
        _ragService = ragService;
    }

    [HttpPost("pergunta")]
    public async Task<IActionResult> Perguntar([FromBody] string pergunta)
    {
        if (string.IsNullOrWhiteSpace(pergunta)) return BadRequest("A pergunta não pode estar vazia.");
        
        var resposta = await _ragService.ResponderPerguntaAsync(pergunta);
        return Ok(new { resposta });
    }
}
