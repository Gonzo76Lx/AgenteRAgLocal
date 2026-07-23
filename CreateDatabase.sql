-- Script de criação da Base de Dados e Tabelas para AgenteRAGLocal

CREATE DATABASE AgenteRAG;
GO

USE AgenteRAG;
GO

CREATE TABLE Documentos (
    Id INT PRIMARY KEY IDENTITY(1,1),
    Titulo NVARCHAR(255) NOT NULL,
    CaminhoArquivo NVARCHAR(500) NOT NULL,
    Extensao NVARCHAR(10) NOT NULL,
    DataUpload DATETIME DEFAULT GETDATE(),
    TamanhoBytes BIGINT,
    QdrantPointId DECIMAL(20,0), -- Armazena o ulong ID usado no Qdrant
    Processado BIT DEFAULT 0,
    Resumo NVARCHAR(MAX) -- Opcional: Resumo gerado pelo LLM
);

CREATE TABLE LogsConversa (
    Id INT PRIMARY KEY IDENTITY(1,1),
    DataConversa DATETIME DEFAULT GETDATE(),
    Pergunta NVARCHAR(MAX),
    Resposta NVARCHAR(MAX),
    ContextoUtilizado NVARCHAR(MAX)
);

CREATE TABLE ConhecimentosManuais (
    Id INT PRIMARY KEY IDENTITY(1,1),
    Titulo NVARCHAR(255) NOT NULL,
    ConteudoHtml NVARCHAR(MAX) NOT NULL,
    DataCriacao DATETIME DEFAULT GETDATE(),
    Processado BIT DEFAULT 0
);

CREATE INDEX IX_Documentos_Processado ON Documentos(Processado);
CREATE INDEX IX_ConhecimentosManuais_Processado ON ConhecimentosManuais(Processado);
GO
