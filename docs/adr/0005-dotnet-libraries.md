# ADR-0005: bibliotecas .NET — Confluent.Kafka, StackExchange.Redis e Npgsql

| Status | Aceito |
|---|---|
| Data | 2026-12-07 |
| Decisor | Henrique |
| Origem | RFC-0001 (D-13, D-14, D-21), case §2.2, §6 |

## Contexto

O case deixa as bibliotecas livres, desde que justificadas. O worker precisa decidir quando o offset é confirmado ([ADR-0003](0003-snapshot-replay-offsets-durability.md)) e executar scripts Lua ([ADR-0001](0001-ordering-and-idempotency.md)). Os writers executam quatro comandos SQL.

## Decisão

| Uso | Biblioteca |
|---|---|
| Kafka (worker) | `Confluent.Kafka` |
| Valkey (worker) | `StackExchange.Redis` |
| PostgreSQL (writers) | `Npgsql`, sem ORM |

Versões fixadas na [SPEC](../spec/0001-vehicle-cache.md#versões-fixadas).

## Raciocínio

- **`Confluent.Kafka`:** cliente oficial sobre o librdkafka e o mais usado em .NET; expõe `EnableAutoOffsetStore`, `StoreOffset` e `AutoOffsetReset`, o centro do desenho.
- **`StackExchange.Redis`:** madura e compatível com o protocolo; o `ScriptEvaluateAsync` usa `EVALSHA` e recarrega o script quando o Valkey o perde (comportamento documentado pela biblioteca, sem teste automatizado; conferido à mão com `SCRIPT FLUSH` e o worker de pé, que seguiu sem reiniciar).
- **`Npgsql`:** o `WHERE updated_at <` do contrato fica explícito no código.

## Alternativas consideradas

| Alternativa | Por que não |
|---|---|
| KafkaFlow | camada sobre o `Confluent.Kafka`, sem necessidade |
| Streamiz | topologias e state stores que o desenho não usa |
| MassTransit, Silverback | escondem o controle de offset |
| Valkey GLIDE | binding C# recente; risco de API instável |
| EF Core, Dapper | nada a ganhar em quatro comandos |

## Trade-offs aceitos

- Dependência nativa (librdkafka) na imagem do worker.
- A biblioteca do Valkey é feita para Redis; recursos exclusivos do Valkey podem não estar expostos.

## Onde esta decisão quebra

- Plataforma sem binário do librdkafka não roda o worker.
- Uma divergência de protocolo entre Valkey e Redis afetaria a biblioteca.

## Verificação

- Testes dos scripts contra um Valkey real e do laço de consumo contra um Kafka real.
- `dotnet build` sem warnings com as versões fixadas.
