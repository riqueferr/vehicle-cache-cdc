# ADR-0002: um hash por veículo, delete como marca com versão e entrada parcial na corrida entre streams

| Status | Aceito |
|---|---|
| Data | 2026-12-07 |
| Decisor | Henrique |
| Origem | RFC-0001 (D-05 a D-07), case §1, §2.2, §2.3, §3.3 |

## Contexto

O leitor precisa obter estado e posição em um round trip, sem cálculo (NFR-05). A representação do delete tem de preservar as versões do [ADR-0001](0001-ordering-and-idempotency.md), e uma posição pode chegar antes de qualquer evento do seu veículo (HC-05). O replay compara chaves, campos e valores (Q-09).

## Decisão

### Chave e campos

Um hash por veículo, `vehicle:<vehicle_id>`, lido com `HGETALL`.

| Campo | Origem |
|---|---|
| `state`, `updated_at` | `after` do evento de veículo |
| `deleted_at` | `before.updated_at` do `op=d` |
| `deleted` | derivado: `1` ou `0`, regravado a cada evento |
| `lat`, `lng`, `recorded_at`, `position_id` | linha de `positions`; os quatro entram e saem juntos |

- **Carimbos:** inteiro em microssegundos desde a época Unix, como texto. A fração de largura variável do ISO-8601 quebraria a comparação de texto.
- **`lat` e `lng`:** o token numérico do JSON do evento, sem converter para `double`.
- Nada vem do relógio de processamento, e não há TTL.

### Delete

- `state` e `updated_at` **continuam** no hash; o leitor vê `deleted=1` junto com o último estado conhecido.
- A posição com `recorded_at ≤ deleted_at` é removida inteira.
- **Tombstone** (valor nulo): ignorado. O delete está no `op=d`, e o tombstone não tem carimbo.
- **Reinserção:** um insert mais novo que `deleted_at` torna o veículo visível (`deleted=0`); o `deleted_at` continua filtrando posições velhas.
- `DECOMMISSIONED` é um estado comum, não um delete (Q-04).

### Posição antes do veículo

A posição é gravada no hash mesmo sem estado, com `deleted=0` (ou `1`, se houver delete anterior). O leitor lê "sem `state`" como veículo ainda desconhecido. Quando o veículo chega, o estado entra no mesmo hash.

## Raciocínio

- Uma chave dá leitura atômica de estado e posição e escrita condicional sem transação entre chaves.
- Apagar o estado no delete tornaria o resultado dependente da ordem: `up(5), del(8), up(3)` gravaria o estado velho, e `up(3), up(5), del(8)` o deixaria vazio.
- Remover só `lat` e `lng` deixaria `recorded_at` conforme a ordem de chegada, e o cache final dependeria da intercalação.
- A entrada parcial mostra o veículo no mapa assim que a posição chega, sem passo de junção.

## Alternativas consideradas

| Alternativa | Por que não |
|---|---|
| chaves separadas para estado e posição | leitura não atômica; delete e corrida exigem coordenar duas chaves |
| JSON numa string | toda escrita condicional decodifica e recodifica o documento |
| histórico de posições em sorted set | ninguém lê |
| remover a chave no delete | perde o `deleted_at`, e um evento velho ressuscita o veículo (HC-06) |
| marca de delete com TTL | depende do relógio local |
| tratar o tombstone como delete | sem carimbo; reentregue depois de uma reinserção, apagaria o veículo |
| estrutura pendente para a posição sem veículo | junção entre chaves, e o leitor não a enxerga no intervalo |
| descartar a posição ou guardá-la em memória | o resultado depende de qual tópico chegou primeiro, ou se perde no restart |

## Trade-offs aceitos

- O leitor precisa olhar `deleted` antes de usar `state` e tratar a entrada sem `state`.
- `deleted` é redundante, para não haver cálculo na leitura.

## Onde esta decisão quebra

- **Nenhuma chave sai do Valkey:** a memória cresce com todos os ids já vistos, inclusive os de veículos deletados ou que nunca existiram. Por isso o `noeviction` ([ADR-0003](0003-snapshot-replay-offsets-durability.md)).
- Não atende histórico de posições nem consulta geográfica, que não foram pedidos.
- A exportação por `SCAN` é O(n): serve à verificação do replay, não à leitura em produção.

## Verificação

- TB-05 (delete, reinserção, tombstone) e TB-06 (posição antes do veículo).
- Teste do parser com o evento real: `lat` `10.123456789012344` chega ao hash com o mesmo texto.
- `just e2e`: a view lida com `HGETALL` é igual à esperada.
