# Test Behaviors: cache de veículos

| Status | Aprovado |
|---|---|
| Data | 2026-12-07 |
| SPEC | [SPEC-0001](../spec/0001-vehicle-cache.md) |

Os ids, os testes, os níveis e os defeitos são os da [tabela de testes da SPEC-0001](../spec/0001-vehicle-cache.md#testes). Este documento escreve o Given/When/Then de cada id e não cria ids novos.

**Convenções:**

- **Carimbos:** horários de 2026-12-07 em UTC. No hash, ficam em microssegundos desde a época Unix.
- **"O hash":** o resultado de `HGETALL vehicle:<id>`. Toda asserção é sobre o estado final do cache, nunca sobre "não lançou exceção".
- **Eventos:**
  - `c`, `u`, `d`, `r` são eventos CDC de `vehicles`, com o `op` correspondente;
  - `P(id, position_id, lat, lng, recorded_at)` é um `c` de `positions`.
- **★ (crítico, Q-13):** o teste é automatizado e foi visto falhar contra o defeito indicado, que depois foi revertido (AC-05).
- **Cenário do e2e:** os veículos citados (`v-01` a `v-07`) são os da [tabela do cenário](../spec/0001-vehicle-cache.md#cenário-do-just-e2e).

## Cenário TB-01: atualização de estado refletida

- **Origem:** case §3.3; FR-02; ADR-0001.
- **Given** o hash de `v-01` vazio.
- **When** chega `c v-01 REGISTERED 10:00` e depois `u v-01 ACTIVE 10:10`.
- **Then** o hash é `state=ACTIVE`, `updated_at=10:10`, `deleted=0`, sem campo de posição.
- **E** um `u v-02 DECOMMISSIONED 10:12` sobre `ACTIVE 10:11` deixa `state=DECOMMISSIONED`, `deleted=0`: é um estado comum (Q-04).
- **Testes:** `StateScriptTests`; e2e (`v-01`, `v-02`, `v-05`).
- **Defeito:** script de estado que não grava.

## Cenário TB-02: nova posição refletida

- **Origem:** case §3.3; FR-03; ADR-0001.
- **Given** `v-01` com `state=ACTIVE 10:00` e a posição `P(v-01, 1, -23.55, -46.63, 10:01)`.
- **When** chega `P(v-01, 5, -23.56, -46.64, 10:10)`.
- **Then** o hash tem `lat=-23.56`, `lng=-46.64`, `recorded_at=10:10` e `position_id=5`, e `state` e `updated_at` continuam os mesmos.
- **Testes:** `PositionScriptTests`; e2e (`v-01`).
- **Defeito:** script de posição que não grava.

## Cenário TB-03 ★: posição ou estado antigo ignorado

- **Origem:** case §3.3; HC-01, HC-02, AC-15; FR-05; ADR-0001.
- **Posição velha (HC-01):**
  - **Given** `v-01` com a posição `10:10` (`position_id=5`);
  - **When** chega `P(v-01, 8, -23.4, -46.5, 10:05)`;
  - **Then** o hash continua com a posição de `10:10` e `position_id=5`.
- **Empate de posição:**
  - **Given** `v-02` com o hash vazio;
  - **When** chegam `P(v-02, 11, …, 10:16)` e `P(v-02, 12, …, 10:16)`, nas duas ordens;
  - **Then** o hash termina igual nas duas ordens, com `position_id=12`, o maior.
- **Estado velho (HC-02):**
  - **Given** `v-05` com `state=IDLE`, `updated_at=10:11`;
  - **When** chega `u v-05 ACTIVE 10:05`;
  - **Then** o hash não muda.
  - No banco, o writer recusa esse update (contrato do ADR-0001), e o evento não existe no log.
- **Estado velho que chega pelo CDC (e2e, fase 2):**
  - **Given** `v-05` com `state=IDLE`, `updated_at=10:11`;
  - **When** um update sem a cláusula grava `MAINTENANCE 10:06` no banco e o evento chega ao worker;
  - **Then** o cache continua `IDLE`, `updated_at=10:11`.
- **Empate de estado:**
  - **Given** o hash de `v-08` vazio;
  - **When** chegam `u v-08 ACTIVE 10:00` e `u v-08 IDLE 10:00`, nas duas ordens;
  - **Then** o hash termina com `state=IDLE` nas duas ordens, o maior byte a byte.
- **Qualquer ordem de chegada (AC-15):**
  - **Given** 200 históricos de 1 a 3 veículos, gerados com uma seed fixa e carimbos num intervalo pequeno, para forçar empates;
  - **When** cada histórico é aplicado em 5 permutações, com 30 % dos eventos repetidos;
  - **Then** cada hash é igual ao do `ReferenceProjection` para o mesmo histórico;
  - se falhar, a seed é impressa.
- **Testes:** `PositionScriptTests`, `StateScriptTests`, `ProjectionPropertyTests`; e2e (fase 2: `v-01` para a posição, `v-05` para o estado).
- **Defeito:** script sem comparação de versão (`SET` cego).

## Cenário TB-04 ★: evento CDC duplicado sem efeito

- **Origem:** case §3.3; HC-03a, HC-03b, HC-04; FR-06; ADR-0001.
- **Tipo A, o mesmo evento de novo (HC-03a, HC-03b):**
  - **Given** um hash depois de uma sequência de eventos de estado, delete e posição;
  - **When** cada evento da sequência é aplicado de novo, com o mesmo conteúdo;
  - **Then** o hash inteiro, `position_id` incluído, fica idêntico ao de antes.
- **Tipo B, insert duplicado (HC-04):**
  - **Given** `v-02` com `state=DECOMMISSIONED 10:12` e a posição de `10:01`;
  - **When** chegam `P(v-02, 11, -22.95, -43.21, 10:16)` e `P(v-02, 12, -22.95, -43.21, 10:16)`, duas linhas com o mesmo conteúdo;
  - **Then** `lat`, `lng` e `recorded_at` ficam iguais aos de um insert único, e `position_id=12`.
- **Testes:** `*ScriptTests`, `ProjectionPropertyTests`; e2e (`v-02` na fase 2, e o reconsumo A = B do TB-08).
- **Defeito:** campo derivado do processamento no hash, por exemplo um contador ou um `processed_at`.

## Cenário TB-05 ★: delete e tombstone

- **Origem:** case §3.3; HC-06, Q-14, AC-23; FR-07; ADR-0001, ADR-0002, ADR-0004.
- **Delete de veículo com posição:**
  - **Given** `v-04` com `state=ACTIVE 10:00` e a posição de `10:02`;
  - **When** chegam `u v-04 ACTIVE 10:13` (o `UPDATE` prévio do contrato de delete) e `d v-04` com `before.updated_at=10:13`;
  - **Then** o hash é:
    - `state=ACTIVE`, `updated_at=10:13`, `deleted_at=10:13`, `deleted=1`;
    - nenhum dos quatro campos de posição.
  - No empate de `updated_at` com `deleted_at`, o delete vence.
- **Ordem entre posição e delete:**
  - **Given** o hash vazio;
  - **When** chegam uma posição de `10:05` e um delete de `10:08`, nas duas ordens;
  - **Then** o hash termina igual nas duas ordens, sem campo de posição.
- **Posição posterior ao delete (Q-14):**
  - **Given** `v-04` deletado em `10:13`;
  - **When** chega `P(v-04, 9, -19.95, -43.95, 10:15)`;
  - **Then** os quatro campos de posição são gravados, e `deleted` continua `1`.
- **Posição anterior ao delete, atrasada (HC-06):**
  - **Given** `v-07` deletado em `10:13`, sem posição;
  - **When** chega `P(v-07, 10, -15.78, -47.93, 10:09)`;
  - **Then** o hash não muda.
- **Delete repetido ou mais velho:**
  - **Given** `v-04` deletado em `10:13`;
  - **When** chega o mesmo `d`, ou um `d` com `10:10`;
  - **Then** o hash não muda.
- **Delete antes de qualquer estado:**
  - **Given** o hash de `v-09` vazio;
  - **When** chega `d v-09` com `10:13`, e depois `c v-09 REGISTERED 10:00`;
  - **Then** o hash é `state=REGISTERED`, `updated_at=10:00`, `deleted_at=10:13`, `deleted=1`.
- **Reinserção (AC-23):**
  - **Given** `v-04` deletado em `10:13`;
  - **When** chegam `c v-04 REGISTERED 10:20` e depois `u v-04 IDLE 10:11`, mais velho que o delete;
  - **Then** o hash é `state=REGISTERED`, `updated_at=10:20`, `deleted_at=10:13`, `deleted=0`.
- **Tombstone:**
  - **Given** uma mensagem de `fleet.public.vehicles` com valor nulo;
  - **When** o parser a lê;
  - **Then** nenhum comando é gerado e o cache não muda.
- **Testes:** `DeleteScriptTests`, `PositionScriptTests`, `CdcEventParserTests`; e2e (`v-04`, `v-07`).
- **Defeitos:** remoção parcial da posição no delete; posição gravada sem o filtro do delete.

## Cenário TB-06 ★: posição antes do veículo existir

- **Origem:** case §3.3; HC-05; FR-08; ADR-0002.
- **Given** o hash de `v-06` vazio.
- **When** chega `P(v-06, 6, -25.43, -49.27, 10:12)`.
- **Then** o hash tem os quatro campos de posição e `deleted=0`, sem `state`.
- **When** depois chega `c v-06 REGISTERED 10:14`.
- **Then** o hash tem `state=REGISTERED`, `updated_at=10:14`, a mesma posição e `deleted=0`. É o mesmo hash da ordem inversa.
- **E**, com um delete anterior e nenhum estado (`d v-10` com `10:13`), uma `P(v-10, …, 10:15)` é gravada com `deleted=1`.
- **Testes:** `PositionScriptTests`; e2e (`v-06`).
- **Defeito:** descartar a posição quando o veículo ainda não tem estado.

## Cenário TB-07 ★: restart do worker sem perda

- **Origem:** case §3.3; AC-16, HC-08; FR-10; ADR-0003.
- **Given:**
  - Kafka e Valkey reais (Testcontainers);
  - os eventos de uma sequência conhecida produzidos nos dois tópicos;
  - o `ProjectionWorker` real, com um `ICacheWriter` de teste que envolve o `ValkeyCacheWriter`.
- **When** no evento N o writer de teste lança uma exceção. Há duas execuções:
  - antes de delegar ao escritor real;
  - depois de delegar.
- **Then:**
  - o worker encerra com `ExitCode` diferente de zero, sem armazenar o offset do evento N;
  - o `Close()` confirma os offsets armazenados, e o offset confirmado do group é exatamente N − 1;
  - um worker novo, no mesmo group, consome até o fim;
  - o hash de cada veículo é igual ao de aplicar a sequência uma vez.
- **Testes:** `ProjectionWorkerTests`.
- **Defeito:** `StoreOffset` antes do `ApplyAsync`. Na queda antes de delegar, o evento N é perdido e a view diverge.

## Cenário TB-08 ★: replay do offset 0 gera cache idêntico

- **Origem:** case §3.3; AC-03, AC-17, Q-09; FR-11; ADR-0003, SPEC-0001.
- **Given** o cache A, exportado depois de a fase 2 do e2e convergir e o worker parar.
- **Reconsumo sem esvaziar (A = B, AC-17):**
  - **When** os offsets do group voltam ao início do log e o worker sobe, converge e para;
  - **Then** o export B é igual a A: as mesmas chaves, os mesmos campos e os mesmos valores, versões incluídas.
- **Reconstrução (A = C, AC-03):**
  - **When** todas as chaves `vehicle:*` são apagadas (o `SCAN` volta vazio), os offsets voltam ao início e o worker sobe, converge e para;
  - **Then** o export C é igual a A.
- Cada conferência que falha imprime o próprio nome, e o `just e2e` termina com código diferente de zero.
- **Testes:** e2e (`replay.sh`).
- **Defeitos:**
  - `processed_at` regravado a cada evento faz A = B falhar;
  - `processed_at` gravado só se ausente faz A = C falhar;
  - pular o reset dos offsets deixa C vazio.

## Cenário TB-09: transição snapshot → streaming

- **Origem:** case §2.2; HC-07, HC-07b, AC-22; FR-09; ADR-0003.
- **`op=r` velho depois de streaming novo (HC-07):**
  - **Given** `v-01` com `state=ACTIVE`, `updated_at=10:10`, vindo de um `u`;
  - **When** chega `r v-01 REGISTERED 10:00`;
  - **Then** o hash não muda.
- **Transação que cruza o ponto de snapshot (HC-07b):**
  - **Given** o hash de `v-01` vazio;
  - **When** chega o `r v-01 REGISTERED 10:00`, com o `source.lsn` do ponto de snapshot, e depois o `u v-01 ACTIVE 10:03` da transação, com `source.lsn` menor;
  - **Then** o hash é `state=ACTIVE`, `updated_at=10:03`.
- Os eventos passam pelo `CdcEventParser` e pelo `ValkeyCacheWriter`, o caminho de escrita real.
- **Testes:** `SnapshotTransitionTests`; e2e (fase 0 lida pelo snapshot).
- **Defeito:** versão tirada de `source.lsn` ou de `ts_ms` em vez de `updated_at`.

## Cobertura obrigatória (case §3)

| Comportamento | TB | Nível | Automatizado |
|---|---|---|---|
| Atualização de estado refletida | TB-01 | integração (Valkey) e e2e | sim |
| Nova posição refletida | TB-02 | integração (Valkey) e e2e | sim |
| Posição ou estado fora de ordem ignorado | TB-03 ★ | integração (Valkey), propriedade e e2e | sim |
| Evento CDC duplicado sem efeito | TB-04 ★ | integração (Valkey), propriedade e e2e | sim |
| Delete/tombstone remove ou marca | TB-05 ★ | unitário, integração (Valkey) e e2e | sim |
| Posição antes do veículo existir | TB-06 ★ | integração (Valkey) e e2e | sim |
| Restart do worker sem perda | TB-07 ★ | integração (Kafka e Valkey) | sim |
| Replay do offset 0 gera cache idêntico | TB-08 ★ | e2e | sim |
| Snapshot → streaming (case §2.2) | TB-09 | integração (Valkey) e e2e | sim |
