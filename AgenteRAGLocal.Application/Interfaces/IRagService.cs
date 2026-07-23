namespace AgenteRAGLocal.Application.Interfaces;

public interface IRagService
{
    Task<string> ResponderPerguntaAsync(string pergunta);
    Task ProcessarDocumentoAsync(int documentoId, string filePath);
    Task ProcessarConhecimentoManualAsync(int conhecimentoId);
    Task RemoverVetoresDocumentoAsync(int documentoId);
    Task RemoverVetoresConhecimentoManualAsync(int conhecimentoId);
    Task EspurgarQdrantTotalAsync();
}
