# ADR-0001: ordenação pela própria linha, escrita condicional em Lua e idempotência por versão

| Status | Aceito |
|---|---|
| Data | 2026-12-07 |
| Decisor | Henrique |
| Origem | RFC-0001 (D-01 a D-04), case §1, §2.1, §2.2, §7 |

## Contexto

O case pede para decidir o que "mais novo" significa (LSN, `ts_ms` ou carimbo de negócio, §7) e exige que um evento velho nunca sobrescreva um novo, mesmo com reentrega, replay e dois tópicos particionados de forma independente. Três armadilhas precisam ser evitadas:

- o LSN de uma mudança não ordena o snapshot em relação ao streaming (HC-07b);
- uma posição "mais velha que o delete" (Q-07, Q-14) exige que o delete e as posições sejam comparáveis;
- comparar e escrever no cliente não é seguro quando dois consumidores escrevem a mesma chave num rebalance (Q-11).

## Decisão

### Contrato de escrita em `vehicles`

Carimbos em UTC, truncados em microssegundos, na mesma base de relógio do writer de posições. Transações em `READ COMMITTED`.

- **Update**, sempre condicional. Um update fora de ordem afeta 0 linhas:

  ```sql
  UPDATE vehicles SET state = @state, updated_at = @updated_at
   WHERE vehicle_id = @vehicle_id AND updated_at < @updated_at;
  ```

- **Delete**, numa transação que grava o instante do delete antes de apagar:

  ```sql
  BEGIN;
  UPDATE vehicles SET updated_at = @deleted_at
   WHERE vehicle_id = @vehicle_id AND updated_at < @deleted_at;
  DELETE FROM vehicles WHERE vehicle_id = @vehicle_id;
  COMMIT;
  ```

- **Insert e reinserção:** carimbo posterior a qualquer delete anterior do mesmo `vehicle_id`.

### Projeção

Por veículo, três registros independentes. Cada um guarda um máximo e só é trocado por uma chave estritamente maior:

| Registro | Alimentado por | Chave de ordenação |
|---|---|---|
| estado | `op` `c`, `u`, `r` | `(updated_at, state)`; o `state` desempata byte a byte |
| delete | `op=d` | `before.updated_at`; nunca é apagado |
| posição | eventos de `positions` | `(recorded_at, position_id)` |

Regras derivadas, aplicadas no mesmo passo atômico:

- uma posição só é aceita se `recorded_at > deleted_at`, e um delete mais novo remove a posição com `recorded_at ≤ deleted_at`;
- o veículo está **deletado** quando há `deleted_at` e não há estado ou `updated_at ≤ deleted_at`. No empate, o delete vence.

`source.lsn`, `source.sequence` e `ts_ms` não entram na ordenação.

### Escrita condicional

Um script Lua por tipo de evento (estado, delete, posição), executado no Valkey com `EVALSHA` sobre a chave `vehicle:<id>`. Se o Valkey perder o cache de scripts, a biblioteca o reenvia (ADR-0005; conferido à mão com `SCRIPT FLUSH` e o worker de pé).

### Idempotência

Nenhum armazenamento de deduplicação: aplicar de novo um evento não supera o máximo guardado.

## Raciocínio

- **Carimbo monotônico por linha:** em `READ COMMITTED`, um update concorrente espera o lock e reavalia o `WHERE`. A ordem do log de uma linha coincide com a do carimbo, e cache e banco concordam.
- **Snapshot:** o `op=r` carrega o carimbo da linha lida; qualquer mudança em voo grava um carimbo maior ou igual e vence. O HC-07b se resolve sem LSN.
- **Delete no domínio das posições:** `deleted_at` é o instante do delete, no mesmo relógio do `recorded_at`.
- **Determinismo:** máximos numa ordem total são comutativos e idempotentes. Duplicatas, intercalação dos tópicos, reentrega, restart e replay não mudam o resultado.
- **`position_id` como desempate:** está na própria linha, é único e deixa o insert duplicado convergir.
- **Script no servidor:** comparação e escrita atômicas, num round trip, sem laço de retry.

## Alternativas consideradas

| Alternativa | Por que não |
|---|---|
| ordenar por `source.lsn` ou pelo LSN de commit | inversão no snapshot (HC-07b), e o delete deixaria de ser comparável com o `recorded_at` das posições |
| `source.ts_ms` | tempo de commit, não de negócio; no snapshot é a hora da leitura |
| ordem do log (o último evento vence) | um update fora de ordem aceito pelo banco sobrescreve o estado mais novo |
| banco aceitando o update antigo, cache pelo carimbo | a linha passa a dizer um estado e o cache outro: o cache deixa de refletir o estado atual da origem. Em troca, o estado velho chegaria ao worker pelo CDC |
| delete sem o `UPDATE` prévio | `deleted_at` seria o do último update, e posições anteriores ao delete continuariam visíveis |
| `WATCH`/`MULTI` | laço de retry e vários round trips para o mesmo resultado |
| Valkey Functions | exigem passo de carga no deploy; sem ganho para um worker |
| deduplicação por offset ou por LSN | o offset não pega a reemissão do Debezium (HC-03b); o conjunto de LSNs cresce sem limite ou expira pelo relógio |

## Trade-offs aceitos

- **Dentro do contrato, o update de estado fora de ordem não vira evento:** o banco o recusa, e o worker só recebe estado velho por reentrega, restart e replay. Para o `just e2e` provar a escrita condicional, o writer tem uma injeção de falha (`bypass_guard`) que omite a cláusula, como faria um produtor fora do contrato (case §2.1). O cache ignora o estado velho e, para essa linha, diverge do banco de propósito.
- O delete gera um `op=u` extra antes do `op=d`; no mesmo carimbo, o delete vence.
- A regra de ordenação vive em Lua e só é provada contra um Valkey real.
- Todo evento reprocessado ainda custa um round trip.

## Onde esta decisão quebra

- **Escritor fora do contrato:** um `DELETE` simples ainda marca o veículo como deletado, mas deixa visíveis as posições entre o último update e o delete. Um update sem a cláusula não chega ao cache ou chega fora de ordem.
- **Delete com carimbo mais velho que a linha:** o `UPDATE` prévio afeta 0 linhas, mas o `DELETE` apaga. O `deleted_at` vira o `updated_at` da linha, e posições posteriores a ele continuam visíveis com `deleted=1`. Ao contrário do update, o delete fora de ordem não é recusado.
- **Relógios:** um writer adiantado bloqueia updates legítimos; relógios diferentes entre os writers mudam quais posições o delete remove.
- **Reinserção com carimbo menor ou igual ao `deleted_at`:** o cache mostra o veículo deletado e a linha existe no banco.
- **Mesmo `recorded_at` com coordenadas diferentes:** vence o maior `position_id`, que pode não ser o último confirmado.
- **Números em Lua:** `tonumber` perde precisão acima de 2^53, e `tostring` formata com 14 dígitos. O script grava a string recebida em `ARGV` e usa `tonumber` só para comparar. A comparação de texto do desempate usa `string.byte`, sem depender de locale.

## Verificação

- Testes dos scripts contra um Valkey real, com o hash esperado calculado à mão (TB-01 a TB-06).
- Teste de propriedade (AC-15): históricos aleatórios, com permutações e reentregas, comparados a um modelo de referência em C#.
- TB-09: `op=r` velho depois de streaming novo e a sequência do HC-07b.
- Contrato do writer: conferido à mão contra um PostgreSQL ([evidências](../spec/0001-vehicle-cache.md#evidências-de-verificação)); o `just e2e` exige `refusedUpdates > 0` e, para a injeção sem a cláusula, que o banco tenha gravado o estado velho e que o cache não o tenha. Não há teste de integração dedicado (corte registrado no README).
