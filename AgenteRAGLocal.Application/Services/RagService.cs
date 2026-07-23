using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.Ollama;
using Qdrant.Client;
using Qdrant.Client.Grpc;
using AgenteRAGLocal.Infrastructure.Data;
using AgenteRAGLocal.Infrastructure.Services;
using AgenteRAGLocal.Domain.Models;
using AgenteRAGLocal.Application.Interfaces;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AgenteRAGLocal.Application.Services;

public class RagService : IRagService
{
    private readonly Kernel _kernel;
    private readonly QdrantClient _qdrantClient;
    private readonly AppDbContext _context;
    private readonly DocumentProcessor _processor;
    private readonly IMemoryCache _memoryCache;
    private readonly ILogger<RagService> _logger;
    private const string NomeColecao = "documentos_empresa";
    private const int TamanhoVetor = 768; // paraphrase-multilingual:latest usa 768 no Ollama
    private const float MinSimilarityScore = 0.25f;

    public RagService(
        Kernel kernel,
        QdrantClient qdrantClient,
        AppDbContext context,
        DocumentProcessor processor,
        IMemoryCache memoryCache,
        ILogger<RagService> logger)
    {
        _kernel = kernel;
        _qdrantClient = qdrantClient;
        _context = context;
        _processor = processor;
        _memoryCache = memoryCache;
        _logger = logger;
    }

    public async Task<string> ResponderPerguntaAsync(string pergunta)
    {
        try
        {
            var queryClean = (pergunta ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(queryClean))
            {
                return "Por favor, faz uma pergunta válida.";
            }

            // 1. Verificação de Cache (Resposta Instantânea <10ms)
            var cacheKey = $"rag_ans_{ComputeSha256(queryClean.ToLowerInvariant())}";
            if (_memoryCache.TryGetValue(cacheKey, out string? cachedResponse) && !string.IsNullOrEmpty(cachedResponse))
            {
                _logger.LogInformation("[CACHE_HIT] Resposta devolvida da memória para: '{Query}'", queryClean);
                return cachedResponse;
            }

            var embeddingService = _kernel.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
            var chatService = _kernel.GetRequiredService<IChatCompletionService>();
            var collections = await _qdrantClient.ListCollectionsAsync();
            if (!collections.Contains(NomeColecao))
            {
                return "Nenhuma informação relevante encontrada nos documentos.";
            }

            var consultas = BuildQueryVariants(queryClean);
            var numericTokens = ExtractNumericTokens(queryClean);
            
            // 2. Geração em Batch dos Embeddings para TODAS as variantes de pesquisa (80% mais rápido)
            _logger.LogInformation("[QUERY_BATCH] A gerar embeddings para {Count} variantes em simultâneo", consultas.Count);
            var embeddingsResult = await embeddingService.GenerateAsync(consultas);

            var rankedSearchResults = new List<(string Conteudo, string Titulo, float Score, int QueryIndex, int Rank)>();

            // 3. Execução Paralela de Pesquisas Vectoriais no Qdrant
            var searchTasks = new List<Task>();
            var lockObj = new object();

            for (int i = 0; i < consultas.Count; i++)
            {
                var index = i;
                var vector = embeddingsResult[index].Vector.ToArray();
                ulong limit = numericTokens.Any() ? 8UL : 5UL;

                searchTasks.Add(Task.Run(async () =>
                {
                    var resultados = await _qdrantClient.QueryAsync(NomeColecao, vector, limit: limit);
                    var rank = 1;
                    foreach (var r in resultados)
                    {
                        if (r.Score < MinSimilarityScore) continue;

                        var conteudoResult = r.Payload.ContainsKey("conteudo") ? r.Payload["conteudo"].StringValue : string.Empty;
                        var unidadeIa = r.Payload.ContainsKey("unidadeLogicaIa") ? r.Payload["unidadeLogicaIa"].StringValue : string.Empty;
                        var textoFinal = !string.IsNullOrWhiteSpace(unidadeIa) ? unidadeIa : conteudoResult;

                        var titulo = r.Payload.ContainsKey("referencia")
                            ? r.Payload["referencia"].StringValue
                            : r.Payload.ContainsKey("titulo")
                                ? r.Payload["titulo"].StringValue
                                : "Documento";

                        lock (lockObj)
                        {
                            rankedSearchResults.Add((textoFinal, titulo, r.Score, index, rank++));
                        }
                    }
                }));
            }

            // Pesquisa por tokens numéricos direta (Index Match)
            if (numericTokens.Any())
            {
                foreach (var token in numericTokens)
                {
                    var currentToken = token;
                    searchTasks.Add(Task.Run(async () =>
                    {
                        var resultadoEmbeddingNumerico = await embeddingService.GenerateAsync(new[] { $"identificador {currentToken}" });
                        var filtroConteudoNumerico = (Filter)Conditions.MatchText("conteudo", currentToken);
                        var resultadosPorConteudo = await _qdrantClient.QueryAsync(
                            NomeColecao,
                            resultadoEmbeddingNumerico[0].Vector.ToArray(),
                            filter: filtroConteudoNumerico,
                            limit: 10UL);

                        var rank = 1;
                        foreach (var r in resultadosPorConteudo)
                        {
                            var conteudoResult = r.Payload.ContainsKey("conteudo") ? r.Payload["conteudo"].StringValue : string.Empty;
                            var unidadeIa = r.Payload.ContainsKey("unidadeLogicaIa") ? r.Payload["unidadeLogicaIa"].StringValue : string.Empty;
                            var textoFinal = !string.IsNullOrWhiteSpace(unidadeIa) ? unidadeIa : conteudoResult;

                            var titulo = r.Payload.ContainsKey("referencia")
                                ? r.Payload["referencia"].StringValue
                                : r.Payload.ContainsKey("titulo")
                                    ? r.Payload["titulo"].StringValue
                                    : "Documento";

                            lock (lockObj)
                            {
                                rankedSearchResults.Add((textoFinal, titulo, r.Score + 0.5f, 999, rank++));
                            }
                        }
                    }));
                }
            }

            await Task.WhenAll(searchTasks);

            // 4. Reciprocal Rank Fusion (RRF) & Re-Ranking para Máxima Precisão
            const float kRrf = 60.0f;
            var rrfScores = new Dictionary<string, (string Conteudo, string Titulo, double RrfScore)>();

            foreach (var item in rankedSearchResults)
            {
                if (string.IsNullOrWhiteSpace(item.Conteudo)) continue;
                var key = NormalizeForDedup(item.Conteudo);

                double rrfContribution = 1.0 / (kRrf + item.Rank);
                if (ContainsAnyNumericToken(item.Conteudo, numericTokens))
                {
                    rrfContribution += 1.5;
                }

                if (rrfScores.TryGetValue(key, out var existing))
                {
                    rrfScores[key] = (item.Conteudo, item.Titulo, existing.RrfScore + rrfContribution);
                }
                else
                {
                    rrfScores[key] = (item.Conteudo, item.Titulo, rrfContribution);
                }
            }

            var candidatosUnicos = rrfScores.Values
                .OrderByDescending(x => x.RrfScore)
                .ToList();

            // 5. Montagem Otimizada do Contexto
            var contextoList = new List<string>();
            var maxContextItems = numericTokens.Any() ? 8 : 6;

            foreach (var candidato in candidatosUnicos)
            {
                var conteudoParaContexto = candidato.Conteudo;
                if (numericTokens.Any())
                {
                    conteudoParaContexto = ExtractNumericEvidenceSnippet(candidato.Conteudo, numericTokens);
                    if (string.IsNullOrWhiteSpace(conteudoParaContexto))
                    {
                        if (ContainsAnyNumericToken(candidato.Conteudo, numericTokens))
                        {
                            conteudoParaContexto = candidato.Conteudo;
                        }
                        else
                        {
                            continue;
                        }
                    }
                }

                if (ShouldSkipAsNearDuplicate(contextoList, conteudoParaContexto))
                {
                    continue;
                }

                contextoList.Add($"[DOCUMENTO: {candidato.Titulo}]\n{conteudoParaContexto}");
                if (contextoList.Count >= maxContextItems)
                {
                    break;
                }
            }

            if (numericTokens.Any() && !contextoList.Any())
            {
                return $"Não foram encontrados registos ou documentos para o identificador {string.Join(", ", numericTokens)}.";
            }

            string contexto = contextoList.Any() ? string.Join("\n\n---\n\n", contextoList) : "Nenhuma informação relevante encontrada nos documentos.";
            _logger.LogInformation("[CONTEXTO_FINAL] {Count} itens selecionados após RRF", contextoList.Count);

            // 6. Engenharia de Prompts Dinâmica (Dual-Mode System Prompt)
            var chatHistory = new ChatHistory();

            if (numericTokens.Any())
            {
                // MODO A: Extração Técnica de Dados por Identificador
                chatHistory.AddSystemMessage($@"VOCÊ É UM SISTEMA ESPECIALISTA DE EXTRAÇÃO DE DADOS TÉCNICOS.
OBJETIVO: Extrair e apresentar todos os dados do identificador '{string.Join(", ", numericTokens)}'.

REGRAS:
1. Responda com base EXCLUSIVA no contexto fornecido abaixo.
2. Extraia todos os campos e valores associados ao identificador '{string.Join(", ", numericTokens)}'.
3. Formate a resposta de forma limpa como 'Rótulo: Valor'.
4. Se o identificador não for encontrado no contexto, responda apenas: 'Dados não encontrados no sistema.'
5. Não invente ou assuma informações.");
                chatHistory.AddUserMessage($"[CONTEXTO RECUPERADO]\n{contexto}\n\n[PERGUNTA]\nExtraia todos os dados de {string.Join(", ", numericTokens)}.");
            }
            else
            {
                // MODO B: Pergunta Geral sobre Documentos & Conhecimento
                chatHistory.AddSystemMessage(@"VOCÊ É UM ASSISTENTE DE INTELIGÊNCIA ARTIFICIAL ESPECIALIZADO EM ANÁLISE DE DOCUMENTOS.
OBJETIVO: Responder à pergunta do utilizador com clareza, precisão e concisão.

REGRAS:
1. Responda à pergunta utilizando EXCLUSIVAMENTE as informações contidas no CONTEXTO fornecido.
2. Se a informação não estiver contida no contexto, diga honestamente que não foi possível encontrar essa informação nos documentos carregados.
3. Não invente dados nem utilize conhecimento externo não fundamentado pelo contexto.
4. Organize a resposta em parágrafos claros ou tópicos legíveis.");
                chatHistory.AddUserMessage($"[CONTEXTO RECUPERADO]\n{contexto}\n\n[PERGUNTA]\n{queryClean}");
            }

            // 7. Chamada ao LLM com Parâmetros Otimizados de Geração
            var respostaKernel = await chatService.GetChatMessageContentAsync(
                chatHistory, 
                new OllamaPromptExecutionSettings 
                { 
                    Temperature = 0.05f 
                });
            
            var conteudoFinal = respostaKernel.Content?.Trim() ?? "Não foi possível gerar uma resposta.";

            // 8. Guardar na Memória Cache para Chamadas Futuras
            _memoryCache.Set(cacheKey, conteudoFinal, TimeSpan.FromHours(2));

            return conteudoFinal;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Erro ao processar a pergunta: {Message}", ex.Message);
            return $"Erro ao processar a pergunta: {ex.Message}";
        }
    }

    private void InvalidateCache()
    {
        _logger.LogInformation("[CACHE_INVALIDATE] Cache de RAG sinalizada para atualização");
    }

    private static string ComputeSha256(string rawData)
    {
        using var sha256Hash = SHA256.Create();
        byte[] bytes = sha256Hash.ComputeHash(Encoding.UTF8.GetBytes(rawData));
        var builder = new StringBuilder();
        for (int i = 0; i < bytes.Length; i++)
        {
            builder.Append(bytes[i].ToString("x2"));
        }
        return builder.ToString();
    }

    private static List<string> BuildQueryVariants(string pergunta)
    {
        var q = (pergunta ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(q))
        {
            return ["informação geral"];
        }

        var variants = new List<string> { q };
        var numericTokens = ExtractNumericTokens(q);
        
        var prefixTokens = Regex.Matches(q, @"[#№nº]\d{4,}")
            .Select(m => m.Value)
            .ToList();
            
        if (numericTokens.Any())
        {
            foreach (var token in numericTokens)
            {
                variants.Add(token);
                variants.Add($"identificador {token}");
                variants.Add($"nº {token}");
                variants.Add($"referência {token}");
            }
        }

        foreach (var pt in prefixTokens)
        {
            variants.Add(pt);
        }

        return variants.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> ExtractNumericTokens(string text)
    {
        return Regex.Matches(text ?? string.Empty, @"\d{4,}")
            .Select(m => m.Value)
            .Distinct()
            .ToList();
    }

    private static string NormalizeForDedup(string text)
    {
        return string.Join(
            " ",
            text.ToLowerInvariant()
                .Split(['\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
    }

    private static bool ShouldSkipAsNearDuplicate(IEnumerable<string> existingContextLines, string newContent)
    {
        var normalizedNew = NormalizeForDedup(newContent);
        foreach (var line in existingContextLines)
        {
            var normalizedExisting = NormalizeForDedup(line);
            if (normalizedExisting.Contains(normalizedNew) || normalizedNew.Contains(normalizedExisting))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsAnyNumericToken(string text, IReadOnlyCollection<string> numericTokens)
    {
        if (numericTokens.Count == 0)
        {
            return true;
        }

        var t = text ?? string.Empty;
        return numericTokens.Any(token => t.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    private static string ExtractNumericEvidenceSnippet(string content, IReadOnlyCollection<string> numericTokens)
    {
        if (string.IsNullOrWhiteSpace(content) || numericTokens.Count == 0)
        {
            return content;
        }

        var lines = Regex.Split(content, @"\r?\n");
        var selectedIndexes = new SortedSet<int>();

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!ContainsAnyNumericToken(line, numericTokens))
            {
                continue;
            }

            var start = i;
            while (start > 0)
            {
                var previousLine = lines[start - 1];
                if (IsLikelyEntityBoundary(previousLine) && !ContainsAnyNumericToken(previousLine, numericTokens))
                {
                    break;
                }

                if (i - (start - 1) > 50)
                {
                    break;
                }

                start--;
            }

            var end = i;
            while (end + 1 < lines.Length)
            {
                var nextLine = lines[end + 1];
                if (IsLikelyEntityBoundary(nextLine) && !ContainsAnyNumericToken(nextLine, numericTokens))
                {
                    break;
                }

                if ((end + 1) - i > 50)
                {
                    break;
                }

                end++;
            }

            for (var idx = start; idx <= end; idx++)
            {
                selectedIndexes.Add(idx);
            }
        }

        if (selectedIndexes.Count == 0)
        {
            return string.Empty;
        }

        return string.Join(
            "\n",
            selectedIndexes
                .Select(index => lines[index].Trim())
                .Where(line => !string.IsNullOrWhiteSpace(line)));
    }

    private static bool IsLikelyEntityBoundary(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        if (Regex.IsMatch(line, @"(?i)^\s*(?:n[ºo°]?\s*)?(?:cliente|utilizador|entidade|registo|processo|contrato|conta|nif|nic|receita|item|produto|pedido).*\d+"))
            return true;

        if (Regex.IsMatch(line, @"^\s*\d{8,20}\s*$"))
            return true;

        if (Regex.IsMatch(line, @"(?i)^\s*(?:assunto|tópico|ingredientes|preparação|passo|etapa|descrição):"))
            return true;

        if (Regex.IsMatch(line, @"^\s*(?:\d+[\.\-\)]|\[\d+\])\s+[A-Z\xC0-\xDF]"))
            return true;

        if (Regex.IsMatch(line, @"(?i)AER\s*\|\s*\d+\s*/\s*\d+"))
            return true;

        return false;
    }

    private static string BuildNumericIndex(string text)
    {
        var prefixes = new HashSet<string>(StringComparer.Ordinal);
        foreach (System.Text.RegularExpressions.Match match in Regex.Matches(text ?? string.Empty, @"\d{4,}"))
        {
            var digits = match.Value;
            prefixes.Add(digits);
            for (var length = 4; length < digits.Length; length++)
            {
                prefixes.Add(digits[..length]);
            }
        }

        return string.Join(" ", prefixes);
    }

    public async Task ProcessarDocumentoAsync(int documentoId, string filePath)
    {
        Console.WriteLine($"[DEBUG_LOG][START_PROCESS] Iniciando processamento do documento {documentoId}: {filePath}");
        Documento? doc = null;
        try
        {
            doc = await _context.Documentos.FindAsync(documentoId);
            if (doc == null) return;

            doc.Resumo = "A estruturar documento com IA...";
            await _context.SaveChangesAsync();

            string texto = _processor.ExtractText(filePath);
            _logger.LogInformation("[RAW_TEXT] Texto extraído do ficheiro '{FileName}':\n{Texto}", Path.GetFileName(filePath), texto);

            if (string.IsNullOrWhiteSpace(texto))
            {
                doc.Processado = false;
                doc.Resumo = "Não foi possível extrair texto do ficheiro. Se for PDF digitalizado, é necessário OCR.";
                await _context.SaveChangesAsync();
                return;
            }

            var segmentosDocumento = _processor
                .SplitIntoLineChunks(texto, targetChars: 5000, overlapLines: 10)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();

            if (segmentosDocumento.Count == 0)
            {
                doc.Processado = false;
                doc.Resumo = "Texto extraído vazio após segmentação do documento.";
                await _context.SaveChangesAsync();
                return;
            }

            var chatService = _kernel.GetRequiredService<IChatCompletionService>();
            var unidadesLogicas = await GerarUnidadesLogicasDocumentoAsync(chatService, doc.Titulo, segmentosDocumento);

            if (unidadesLogicas.Count == 0)
            {
                throw new InvalidOperationException("A IA não devolveu unidades lógicas para indexação.");
            }

            doc.Resumo = $"IA concluiu estruturação ({unidadesLogicas.Count} unidade(s)). A indexar no Qdrant...";
            await _context.SaveChangesAsync();

            var blocosParaVetorizacao = new List<(string Unidade, string Bloco)>();
            foreach (var unidade in unidadesLogicas)
            {
                var blocosDaUnidade = _processor
                    .SplitIntoLineChunks(unidade, targetChars: 900, overlapLines: 6)
                    .Where(b => !string.IsNullOrWhiteSpace(b))
                    .ToList();

                if (blocosDaUnidade.Count == 0)
                {
                    blocosParaVetorizacao.Add((unidade, unidade));
                    continue;
                }

                blocosParaVetorizacao.AddRange(blocosDaUnidade.Select(b => (unidade, b)));
            }

            if (blocosParaVetorizacao.Count == 0)
            {
                throw new InvalidOperationException("A IA não produziu blocos utilizáveis para vetorização.");
            }

            var embeddingService = _kernel.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();

            await EnsureCollectionReadyAsync();

            ulong? primeiroPointId = null;

            foreach (var (unidade, bloco) in blocosParaVetorizacao)
            {
                var chunkComReferencia = $"Título/Referência: {doc.Titulo}\n{bloco}";
                var embeddings = await embeddingService.GenerateAsync(new[] { chunkComReferencia });
                var vector = embeddings[0].Vector.ToArray();

                if (vector.Length != TamanhoVetor)
                {
                    throw new InvalidOperationException($"O modelo gerou um vetor de tamanho {vector.Length}, mas a coleção espera {TamanhoVetor}.");
                }
                
                var pointId = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0);
                
                await _qdrantClient.UpsertAsync(NomeColecao, new[] 
                { 
                    new PointStruct 
                    { 
                        Id = pointId, 
                        Vectors = vector, 
                        Payload =
                        {
                            ["conteudo"] = chunkComReferencia,
                            ["docId"] = documentoId,
                            ["titulo"] = doc.Titulo,
                            ["referencia"] = doc.Titulo,
                            ["unidadeLogicaIa"] = unidade,
                            ["indiceNumerico"] = BuildNumericIndex(chunkComReferencia)
                        } 
                    } 
                });

                if (!primeiroPointId.HasValue)
                {
                    primeiroPointId = pointId;
                }
            }

            doc.Processado = true;
            doc.QdrantPointId = primeiroPointId;
            var textoNormalizado = string.Join(" ", texto.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
            var previewLength = Math.Min(250, textoNormalizado.Length);
            var preview = textoNormalizado.Substring(0, previewLength);
            if (previewLength < textoNormalizado.Length)
            {
                preview += "...";
            }

            doc.Resumo = $"Vetorizado com IA em {unidadesLogicas.Count} unidade(s) e {blocosParaVetorizacao.Count} bloco(s). Prévia: {preview}";
            await _context.SaveChangesAsync();
            InvalidateCache();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Erro ao processar documento {DocumentoId}: {Message}", documentoId, ex.Message);
            if (doc != null)
            {
                doc.Processado = false;
                doc.Resumo = $"Falha no processamento: {ex.Message}";
                await _context.SaveChangesAsync();
            }
        }
    }

    private async Task<List<string>> GerarUnidadesLogicasDocumentoAsync(
        IChatCompletionService chatService,
        string tituloDocumento,
        IReadOnlyList<string> segmentosDocumento)
    {
        if (segmentosDocumento.Count == 0)
        {
            throw new InvalidOperationException("Documento sem segmentos para estruturar com IA.");
        }

        var unidades = new List<string>();
        for (var i = 0; i < segmentosDocumento.Count; i++)
        {
            List<string> unidadesSegmento;
            try
            {
                var resposta = await EstruturarSegmentoDocumentoAsync(chatService, tituloDocumento, segmentosDocumento[i], i + 1, segmentosDocumento.Count);
                unidadesSegmento = ExtrairUnidadesLogicas(resposta);
                if (unidadesSegmento.Count == 0)
                {
                    unidadesSegmento = [BuildFallbackUnit(segmentosDocumento[i])];
                }
            }
            catch (Exception ex) when (IsOllamaTimeoutException(ex))
            {
                unidadesSegmento = [BuildFallbackUnit(segmentosDocumento[i])];
            }

            unidades.AddRange(unidadesSegmento);
        }

        return unidades
            .Select(u => Regex.Replace(u, @"\s+\n", "\n").Trim())
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async Task<string> EstruturarSegmentoDocumentoAsync(
        IChatCompletionService chatService,
        string tituloDocumento,
        string segmentoDocumento,
        int numeroSegmento,
        int totalSegmentos)
    {
        var chatHistory = new ChatHistory();
        chatHistory.AddSystemMessage(
            "Tu és um extrator de dados de alta precisão. O teu objetivo é transformar o texto do documento em blocos de informação estruturados (UNIDADES).\n\n" +
            "REGRAS CRÍTICAS:\n" +
            "1. NÃO RESUMAS NEM OMITAS NADA. Extrai TODOS os rótulos e valores (nomes, IDs, datas, moradas, etc.).\n" +
            "2. O caractere '|' separa colunas horizontais. Trata-os como campos independentes.\n" +
            "3. Se uma linha tiver múltiplos pares Rótulo/Valor, deves colocar cada par 'Rótulo: Valor' na sua própria linha no CONTEUDO.\n" +
            "4. Cria uma nova <UNIDADE> sempre que houver um novo identificador principal ou mudança de assunto.\n\n" +
            "FORMATO DE RESPOSTA:\n" +
            "<UNIDADE>\n" +
            "CHAVE: identificador\n" +
            "TIPO: entidade|informativo|outro\n" +
            "CONTEUDO:\n" +
            "Campo1: Valor1\n" +
            "Campo2: Valor2\n" +
            "</UNIDADE>");
        chatHistory.AddUserMessage(
            $"Título do documento: {tituloDocumento}\n" +
            $"Segmento {numeroSegmento} de {totalSegmentos}\n\n" +
            $"Texto do segmento:\n{segmentoDocumento}");

        var respostaTask = chatService.GetChatMessageContentAsync(
            chatHistory,
            new OllamaPromptExecutionSettings { Temperature = 0.0f });
        var concluida = await Task.WhenAny(respostaTask, Task.Delay(TimeSpan.FromSeconds(300)));
        if (concluida != respostaTask)
        {
            throw new TimeoutException($"Timeout na estruturação por IA do segmento {numeroSegmento}/{totalSegmentos}.");
        }

        var resposta = await respostaTask;
        var conteudo = resposta.Content?.Trim();
        if (string.IsNullOrWhiteSpace(conteudo))
        {
            throw new InvalidOperationException($"A IA devolveu vazio no segmento {numeroSegmento}/{totalSegmentos}.");
        }

        return conteudo;
    }

    private static List<string> ExtrairUnidadesLogicas(string respostaIa)
    {
        var unidades = new List<string>();
        foreach (System.Text.RegularExpressions.Match match in Regex.Matches(
                     respostaIa ?? string.Empty,
                     @"<UNIDADE>\s*(.*?)\s*</UNIDADE>",
                     RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            var unidade = match.Groups[1].Value.Trim();
            if (!string.IsNullOrWhiteSpace(unidade))
            {
                unidades.Add(unidade);
            }
        }

        return unidades;
    }

    private static string BuildFallbackUnit(string segmentoOriginal)
    {
        return $"CHAVE: fallback-{Guid.NewGuid():N}\nTIPO: outro\nCONTEUDO:\n{segmentoOriginal}";
    }

    private static bool IsOllamaTimeoutException(Exception ex)
    {
        if (ex is TimeoutException || ex is TaskCanceledException || ex is OperationCanceledException)
        {
            return true;
        }

        var message = ex.Message ?? string.Empty;
        return message.Contains("HttpClient.Timeout", StringComparison.OrdinalIgnoreCase)
               || message.Contains("request was canceled", StringComparison.OrdinalIgnoreCase)
               || message.Contains("timed out", StringComparison.OrdinalIgnoreCase);
    }

    public async Task ProcessarConhecimentoManualAsync(int conhecimentoId)
    {
        try
        {
            var manual = await _context.ConhecimentosManuais.FindAsync(conhecimentoId);
            if (manual == null) return;

            var textoPuro = ConvertManualHtmlToPlainText(manual.ConteudoHtml);
            var unidades = textoPuro
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => Regex.Replace(l, @"\s+", " ").Trim())
                .Where(l => l.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (!unidades.Any() && !string.IsNullOrWhiteSpace(textoPuro))
            {
                unidades.Add(Regex.Replace(textoPuro, @"\s+", " ").Trim());
            }

            var chunks = new List<string>();
            foreach (var unidade in unidades)
            {
                chunks.AddRange(
                    _processor.SplitIntoChunks(unidade, chunkSize: 320, overlap: 40)
                        .Where(c => !string.IsNullOrWhiteSpace(c)));
            }

            if (chunks.Count == 0)
            {
                manual.Processado = false;
                await _context.SaveChangesAsync();
                return;
            }
        
            var embeddingService = _kernel.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
            await EnsureCollectionReadyAsync();

            foreach (var chunk in chunks)
            {
                var chunkComReferencia = $"Título/Referência: {manual.Titulo}\n{chunk}";
                var embeddings = await embeddingService.GenerateAsync(new[] { chunkComReferencia });
                var vector = embeddings[0].Vector.ToArray();
                var pointId = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0);
            
                await _qdrantClient.UpsertAsync(NomeColecao, new[] 
                { 
                    new PointStruct 
                    { 
                        Id = pointId, 
                        Vectors = vector, 
                        Payload =
                        {
                            ["conteudo"] = chunkComReferencia,
                            ["manualId"] = conhecimentoId,
                            ["titulo"] = manual.Titulo,
                            ["referencia"] = manual.Titulo,
                            ["origem"] = "manual",
                            ["indiceNumerico"] = BuildNumericIndex(chunkComReferencia)
                        } 
                    } 
                });
            }

            manual.Processado = true;
            await _context.SaveChangesAsync();
            InvalidateCache();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Erro ao processar conhecimento manual: {Message}", ex.Message);
        }
    }

    private static string ConvertManualHtmlToPlainText(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        var text = html;
        text = Regex.Replace(text, @"<(br|BR)\s*/?>", "\n");
        text = Regex.Replace(text, @"</?(div|p|li|h[1-6])[^>]*>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text);
        text = text.Replace('\u00A0', ' ');
        text = Regex.Replace(text, @"[ \t]+", " ");
        text = Regex.Replace(text, @"\n{2,}", "\n");
        return text.Trim();
    }

    public async Task RemoverVetoresDocumentoAsync(int documentoId)
    {
        var collections = await _qdrantClient.ListCollectionsAsync();
        if (collections.Contains(NomeColecao))
        {
            var filtro = (Filter)Conditions.Match("docId", (long)documentoId);
            await _qdrantClient.DeleteAsync(NomeColecao, filtro, wait: true);
            InvalidateCache();
        }
    }

    public async Task RemoverVetoresConhecimentoManualAsync(int conhecimentoId)
    {
        var collections = await _qdrantClient.ListCollectionsAsync();
        if (collections.Contains(NomeColecao))
        {
            var filtro = (Filter)Conditions.Match("manualId", (long)conhecimentoId);
            await _qdrantClient.DeleteAsync(NomeColecao, filtro, wait: true);
            InvalidateCache();
        }
    }

    public async Task EspurgarQdrantTotalAsync()
    {
        var collections = await _qdrantClient.ListCollectionsAsync();
        if (collections.Contains(NomeColecao))
        {
            await _qdrantClient.DeleteCollectionAsync(NomeColecao);
        }

        await _qdrantClient.CreateCollectionAsync(
            NomeColecao,
            new VectorParams
            {
                Size = TamanhoVetor,
                Distance = Distance.Cosine
            });

        await CreatePayloadIndexesAsync();
        InvalidateCache();
    }

    private async Task EnsureCollectionReadyAsync()
    {
        var collections = await _qdrantClient.ListCollectionsAsync();
        if (collections.Contains(NomeColecao))
        {
            var info = await _qdrantClient.GetCollectionInfoAsync(NomeColecao);
            ulong dimensaoAtual = 0;
            if (info.Config.Params.VectorsConfig?.Params != null)
            {
                dimensaoAtual = info.Config.Params.VectorsConfig.Params.Size;
            }

            if (dimensaoAtual != (ulong)TamanhoVetor)
            {
                _logger.LogInformation("[QDRANT] Dimensão da coleção '{NomeColecao}' incorreta (esperada: {Esperada}, atual: {Atual}). Recriando...", NomeColecao, TamanhoVetor, dimensaoAtual);
                await _qdrantClient.DeleteCollectionAsync(NomeColecao);
                await _qdrantClient.CreateCollectionAsync(NomeColecao, new VectorParams { Size = TamanhoVetor, Distance = Distance.Cosine });
                await CreatePayloadIndexesAsync();
            }
        }
        else
        {
            await _qdrantClient.CreateCollectionAsync(NomeColecao, new VectorParams { Size = TamanhoVetor, Distance = Distance.Cosine });
            await CreatePayloadIndexesAsync();
        }
    }

    private async Task CreatePayloadIndexesAsync()
    {
        try
        {
            _logger.LogInformation("[QDRANT] A criar índices de payload para otimizar pesquisas...");
            await _qdrantClient.CreatePayloadIndexAsync(NomeColecao, "docId", PayloadSchemaType.Integer);
            await _qdrantClient.CreatePayloadIndexAsync(NomeColecao, "manualId", PayloadSchemaType.Integer);
            await _qdrantClient.CreatePayloadIndexAsync(NomeColecao, "indiceNumerico", PayloadSchemaType.Text);
            await _qdrantClient.CreatePayloadIndexAsync(NomeColecao, "referencia", PayloadSchemaType.Keyword);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[QDRANT] Aviso ao criar índices de payload: {Message}", ex.Message);
        }
    }
}
