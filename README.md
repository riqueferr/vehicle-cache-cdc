# NsTech.VehicleCache — cache de veículos orientado a CDC (.NET 10)

View por veículo no Valkey (posição mais recente e estado atual) construída **somente** a partir de Change Data Capture:
PostgreSQL → Debezium → Kafka → worker .NET 10 → Valkey. O worker nunca consulta o banco de origem.

## Como rodar

Pré-requisitos ([SPEC](docs/spec/0001-vehicle-cache.md#decisões-de-implementação)), com as versões testadas:

- Docker (testado: 28.3.3);
- [Nix](https://nixos.org/download/) (testado: 2.36.0), exigido pelo devenv;
- [devenv](https://devenv.sh) (testado: 2.4.0);
- [just](https://just.systems) (testado: 1.59.0). As receitas usam `[script]` e `script-interpreter`, que versões antigas não têm.

No Windows, dentro do WSL2, com a integração do Docker Desktop. O Docker precisa de memória para um nó kind com PostgreSQL, Kafka, Kafka Connect, Valkey e o worker (cerca de 3 GiB com tudo de pé). O `.NET SDK 10`, o `kind`, o `kubectl` e o `devspace` vêm do `devenv`, e cada receita roda dentro dele.

```bash
just up    # cria o cluster kind `fleetcore`, constrói as imagens e sobe o pipeline com o connector registrado
just e2e   # cenário com duplicatas e desordem, comparação com a view esperada e replay do offset 0
```

| Receita | O que faz |
|---|---|
| `just up` | cria o cluster kind `fleetcore` (kubeconfig próprio em `.devenv/kubeconfig`, o `~/.kube/config` não é tocado), constrói as imagens do worker e dos writers, gera as senhas num Secret, sobe PostgreSQL, Kafka, Connect, Valkey e worker e registra o connector |
| `just e2e` | recria o namespace dos dados e roda o cenário em três fases; compara o cache com `e2e/expected-view.tsv` e executa o replay; sai com código diferente de zero e o nome da conferência que falhou |
| `just replay` | replay do offset 0 sobre o ambiente que está de pé: reconsumo sobre o cache (A = B) e reconstrução do cache vazio (A = C) |
| `just load [taxa] [total] [seed]` | writer de posições no modo `run` sobre o ambiente que está de pé (padrão: 200 posições a 10/s, com fora de ordem e duplicatas). Os ids `v-0001`…`v-0010` não têm veículo cadastrado, então viram entradas só com posição |
| `just test` | testes unitários e de integração (Testcontainers, precisa do Docker) |
| `just down` | apaga o cluster e os volumes |

No WSL, clone o repositório no sistema de arquivos do Linux (por exemplo, `~/`), não em `/mnt/c`; foi assim que tudo foi verificado. A primeira execução baixa o ambiente do devenv e as imagens e leva alguns minutos. O `just up` é idempotente: reaproveita o cluster, o Secret e as imagens. O `just e2e` cria o cluster se ele não existir, e recria só o namespace dos dados.

## O que o `just e2e` prova

O cenário ([SPEC](docs/spec/0001-vehicle-cache.md#cenário-do-just-e2e)) é gravado em três fases por Jobs dos mock writers, que escrevem só no PostgreSQL. Entre as fases, o e2e espera a convergência: a linha sentinela da fase no Valkey e o lag zero em todas as partições.

1. **Fase 0, antes do connector:** chega ao worker pelo snapshot (`op=r`).
2. **Fase 1:** estados e posições novos, posição de um veículo que ainda não existe, `DECOMMISSIONED`, deletes.
3. **Fase 2, atrasados:**
   - posição mais velha que a aplicada;
   - posições antes e depois do delete;
   - o insert do veículo cuja posição chegou antes;
   - insert de posição duplicado;
   - update fora de ordem, recusado pelo banco (`refusedUpdates > 0`);
   - update fora de ordem **injetado sem a proteção**, como faria um produtor fora do contrato: o estado velho chega ao worker pelo CDC e precisa ser ignorado.
4. **View:** o cache, lido como um leitor leria (`SCAN` + `HGETALL`), é comparado por `diff` com a view esperada, calculada à mão.
5. **Replay do offset 0** ([ADR-0003](docs/adr/0003-snapshot-replay-offsets-durability.md)), com o worker parado entre as exportações:
   - reconsumo sobre o cache pronto (A = B);
   - reconstrução a partir do cache vazio (A = C).

   As conferências do reset e do apagamento impedem que essas etapas passem sem fazer nada.

> **Por que há duas injeções de estado velho.** Pelo contrato de escrita ([ADR-0001](docs/adr/0001-ordering-and-idempotency.md)), o banco recusa o update mais velho, e ele nunca vira evento. Só isso não provaria nada sobre o worker: a segunda injeção (`bypass_guard` no `e2e/scenario/phase-2.jsonl`) grava o estado velho mesmo assim, e o e2e falha se o worker escrever o estado sem condição. Para essa linha, o banco e o cache ficam diferentes de propósito. A mesma regra é provada no TB-03 e no teste de propriedade dos scripts Lua (`ProjectionPropertyTests`: 200 históricos × 5 permutações com reentrega, comparados a um modelo de referência).

`DECOMMISSIONED` é um estado comum, não um delete: o veículo continua no cache com `deleted=0`. Delete é o `DELETE` da linha, que vira `deleted=1` com `deleted_at` ([ADR-0002](docs/adr/0002-view-model-delete-and-race.md)).

O restart do worker é provado pelo teste de integração do TB-07 (`ProjectionWorkerTests`): um Kafka real e falhas injetadas em pontos exatos. A falha encerra o worker pelo caminho de erro, com o consumidor fechado; um SIGKILL não é simulado pelo teste (foi conferido à mão, [evidências](docs/spec/0001-vehicle-cache.md#evidências-de-verificação)).

## Limitação mais séria

O worker não pula um evento que não consegue ler: a projeção inteira para até haver correção, e o replay para no mesmo ponto ([ADR-0003](docs/adr/0003-snapshot-replay-offsets-durability.md)). Renomear ou remover uma coluna na origem causaria isso. Os casos que o schema aceitava (`vehicle_id` vazio, carimbo `infinity`) são recusados nele, e `UPDATE` ou `DELETE` em `positions` são ignorados, o que significa que uma correção de posição precisa ser um `INSERT` ([ADR-0004](docs/adr/0004-source-and-cdc.md#onde-esta-decisão-quebra)).

## Cortes deliberados

O que ficou de fora, o motivo de cada corte e o que seria feito com mais tempo estão na [SPEC](docs/spec/0001-vehicle-cache.md#cortes-deliberados). Os principais: sem backoff dentro do worker, sem kill do worker no e2e, sem CI, sem health ou métricas, uma só réplica, sem DLQ e Valkey sem senha.

## Testes

`just test` roda 67 testes: 60 do worker e 7 dos writers.

## Onde olhar

- [RFC-0001](docs/rfc/0001-cdc-vehicle-cache-requirements.md) — problema, requisitos e decisões a tomar
- ADRs — [ordenação e idempotência](docs/adr/0001-ordering-and-idempotency.md), [view, delete e corrida entre streams](docs/adr/0002-view-model-delete-and-race.md), [snapshot, replay e offsets](docs/adr/0003-snapshot-replay-offsets-durability.md), [origem e CDC](docs/adr/0004-source-and-cdc.md), [bibliotecas .NET](docs/adr/0005-dotnet-libraries.md)
- [SPEC-0001](docs/spec/0001-vehicle-cache.md) — design e plano de implementação
- [Test Behaviors](docs/tests/0001-vehicle-cache-behaviors.md) — Given/When/Then
- C4 em Mermaid — [contexto](docs/diagrams/c4-context.md), [containers](docs/diagrams/c4-container.md), [componentes do worker](docs/diagrams/c4-component.md)
- `e2e/` — cenário, view esperada e scripts do `just e2e`
