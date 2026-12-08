# SPEC-0001: cache de veículos por CDC — design e plano de implementação

| Status | Aprovada |
|---|---|
| Data | 2026-12-07 |
| ADRs | 0001 a 0005 (todos aceitos) |

Esta SPEC transforma os ADRs em contratos implementáveis (formato de evento, schema do Valkey, scripts, componentes, configuração), registra as decisões de implementação e define a sequência do trabalho.

## Escopo e fora de escopo

**No escopo:**

- o worker .NET 10;
- a app `Writers`, com os dois mock writers;
- o ambiente: devenv, just, devspace, kind e manifests;
- o connector Debezium;
- o `just e2e` com o procedimento de replay;
- os testes;
- o README e o C4.

**Fora do escopo:** [Cortes deliberados](#cortes-deliberados).

## Layout do repositório

```
NsTech.VehicleCache.slnx
Directory.Build.props            net10.0, Nullable, ImplicitUsings, TreatWarningsAsErrors (exceto NU1901–NU1904)
global.json                      só o runner de testes (Microsoft.Testing.Platform); não fixa o SDK
.dockerignore                    bin/, obj/, .git, .env fora do contexto dos Dockerfiles (contexto = raiz)
justfile                         up, down, e2e, replay, load, test (+ receitas internas _*)
devenv.nix  devenv.yaml  devenv.lock
devspace.yaml                    imagens worker e writers; deploy dos manifests
src/
  NsTech.VehicleCache.Worker/    Worker Service (BackgroundService), scripts Lua embutidos, Dockerfile
  NsTech.VehicleCache.Writers/   app console: modos run e replay, Dockerfile
tests/
  NsTech.VehicleCache.Worker.Tests/    unitários + integração (Testcontainers Valkey e Kafka)
    Fixtures/                          eventos reais do spike, byte a byte
  NsTech.VehicleCache.Writers.Tests/   unitário do gerador do modo run
deploy/
  k8s/                           namespace, postgres, kafka, connect, valkey, worker, writers-job (modelo)
  postgres/init.sh               DDL e papéis do ADR-0004 (vira ConfigMap)
  connector/fleet.json           configuração do ADR-0004 (sem senha)
e2e/
  scenario/phase-0.jsonl  phase-1.jsonl  phase-2.jsonl
  expected-view.tsv              golden, calculado à mão
  scripts/                       lib.sh, export-cache.sh, wait-converged.sh, replay.sh (a fase roda pela receita _run-phase)
docs/                            rfc, adr, spec, tests, diagrams
README.md
```

O SDK do .NET vem do devenv. O `global.json` não fixa o SDK: só liga o Microsoft.Testing.Platform no `dotnet test`, que o SDK 10 exige para o xunit.v3 4.x (o VSTest não é mais aceito). O `Directory.Build.props` exclui do `TreatWarningsAsErrors` os avisos de auditoria de vulnerabilidade do NuGet (NU1901–NU1904): eles continuam visíveis no build, mas um alerta publicado para uma versão fixada não derruba o build sem mudança no código. Não há projeto compartilhado entre o worker e os writers: o contrato entre eles é o banco, e um projeto comum criaria a referência que o AC-06 e o AC-07 proíbem.

## Read model

O leitor faz um comando: `HGETALL vehicle:<vehicle_id>` (ADR-0002). A resposta nunca exige cálculo (NFR-05).

| O leitor recebe | Significa | Origem |
|---|---|---|
| hash vazio (chave inexistente) | nenhum evento desse veículo chegou | — |
| `state` ausente, `deleted=0` | posição conhecida, veículo ainda não visto (ou inexistente) | ADR-0002 |
| `state` ausente, `deleted=1` | o delete chegou antes de qualquer estado; pode haver posição posterior ao delete | ADR-0001, ADR-0002 |
| `state` presente, `deleted=0` | veículo existente (qualquer estado); campos de posição presentes se houver posição válida | ADR-0001 |
| `state` presente, `deleted=1` | veículo deletado; `state` é o último estado conhecido; posição só se `recorded_at > deleted_at` | ADR-0002, Q-14 |

Os quatro campos de posição (`lat`, `lng`, `recorded_at`, `position_id`) aparecem sempre juntos ou nunca. `DECOMMISSIONED` é um estado comum (`deleted=0`, Q-04). O leitor ignora `updated_at`, `deleted_at` e `position_id`: são versões, mantidas para a escrita condicional e para a igualdade do replay (Q-09).

Exemplos (carimbos em microssegundos desde a época Unix):

```
# não deletado, com posição (DECOMMISSIONED é um estado comum)
state DECOMMISSIONED  updated_at 1796638320000000  deleted 0
lat -22.95  lng -43.21  recorded_at 1796638560000000  position_id 27

# deletado, com posição posterior ao delete
state ACTIVE  updated_at 1796638380000000  deleted_at 1796638380000000  deleted 1
lat -19.95  lng -43.95  recorded_at 1796638500000000  position_id 31

# posição antes do veículo
deleted 0  lat -25.43  lng -49.27  recorded_at 1796638320000000  position_id 12
```

## Eventos CDC utilizados

| Tópico | Chave (JSON sem schema) | `op` aceitos e campos lidos |
|---|---|---|
| `fleet.public.vehicles` | `{"vehicle_id":"v-001"}` | `r`, `c`, `u`: `after.vehicle_id`, `after.state`, `after.updated_at`; `d`: `before.vehicle_id`, `before.updated_at` |
| `fleet.public.positions` | `{"position_id":1}` | `r`, `c`: `after.position_id`, `after.vehicle_id`, `after.lat`, `after.lng`, `after.recorded_at`; `u`, `d`: ignorados |

- **Tabela do evento:** é o último segmento do nome do tópico (o Debezium nomeia `<prefixo>.<schema>.<tabela>`); um tópico de outra tabela é erro de processamento.
- **O worker não lê a chave da mensagem:** o `vehicle_id` vem do valor, nos dois tópicos. Também não lê `source`, `ts_ms` nem `transaction` (ADR-0001).
- **Valor nulo (tombstone):** ignorado; o offset avança (ADR-0002). Com `tombstones.on.delete=true` (ADR-0004), cada delete é seguido de um.
- **`u` e `d` em `positions`:** ignorados, com aviso no log (tópico, partição e offset), e o offset avança (ADR-0004). A tabela é só de insert, e o `writer` não tem essas permissões nela.
- **`timestamptz`:** string ISO-8601 em UTC. O spike observou sempre 6 casas, mas o parser aceita de 0 a 6 (`^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,6})?Z$`) e converte para microssegundos desde a época Unix, completando a fração com zeros à direita. Comparar o texto erraria (ADR-0002).
- **`lat` e `lng`:** o token numérico do JSON, lido como texto bruto (`JsonElement.GetRawText()`), sem passar por `double` (ADR-0002).
- **Qualquer outra coisa é erro de processamento:**
  - valor que não é um objeto JSON;
  - `op` fora da tabela;
  - campo ausente, nulo ou de tipo errado;
  - `vehicle_id` vazio;
  - carimbo fora do formato.

  O worker encerra, sem pular o evento (ADR-0003).

**Formato** (só os campos que o worker lê; o envelope real traz ainda `source`, `transaction` e `ts_ms`):

```json
{"op":"u","before":{…},"after":{"vehicle_id":"v-001","state":"ACTIVE","updated_at":"2026-12-07T10:00:03.123456Z"}}
{"op":"d","before":{"vehicle_id":"v-002","state":"REGISTERED","updated_at":"2026-12-07T10:00:04.000000Z"},"after":null}
{"op":"c","before":null,"after":{"position_id":4,"vehicle_id":"v-003","lat":10.123456789012344,"lng":20.5,"recorded_at":"2026-12-07T10:00:05.123456Z"}}
```

Os eventos completos (`r`, `c`, `u`, `d`), capturados do Debezium 3.7.1.Final, estão byte a byte em [Fixtures](../../tests/NsTech.VehicleCache.Worker.Tests/Fixtures) e alimentam os testes do parser. Eles provam que:

- **o delete chega com a versão:** o `op=d` traz no `before` o `updated_at` gravado pelo `UPDATE` prévio (ADR-0001);
- **o LSN não ordena o snapshot (HC-07b):** as linhas do snapshot das duas tabelas têm o mesmo `source.lsn`;
- **o texto do `lat` muda na origem:** `10.123456789012345` gravado no PostgreSQL chega como `10.123456789012344`.

## Schema Valkey

Uma chave hash por veículo: `vehicle:<vehicle_id>` (ADR-0002). Todo valor é texto. Os carimbos são inteiros decimais em microssegundos UTC.

| Chave | Campo | Tipo | Origem | Regra de escrita |
|---|---|---|---|---|
| `vehicle:<id>` | `state` | texto livre | `after.state` | junto com `updated_at`, só se `(updated_at, state)` for estritamente maior que o armazenado; o `state` desempata byte a byte (ADR-0001) |
| | `updated_at` | inteiro µs | `after.updated_at` | idem |
| | `deleted_at` | inteiro µs | `before.updated_at` do `op=d` | só se for estritamente maior; nunca é apagado (ADR-0002) |
| | `deleted` | `0` ou `1` | derivado | regravado em todo evento: `1` se existe `deleted_at` e (não há `updated_at` ou `updated_at ≤ deleted_at`) |
| | `lat`, `lng` | token numérico do JSON | `after.lat`, `after.lng` | os quatro campos de posição juntos, só se `recorded_at > deleted_at` (ou não há `deleted_at`) e `(recorded_at, position_id)` for estritamente maior que o armazenado (ADR-0001) |
| | `recorded_at` | inteiro µs | `after.recorded_at` | idem |
| | `position_id` | inteiro | `after.position_id` | idem |

Quando `deleted_at` sobe e a posição armazenada tem `recorded_at ≤ deleted_at`, os quatro campos de posição são removidos juntos (ADR-0002). Nada no hash vem do relógio, e não há TTL (Q-09).

### Scripts Lua

Um script por tipo de evento, embutido no assembly do worker (`EmbeddedResource`) e executado com `IDatabase.ScriptEvaluateAsync` (ADR-0001, ADR-0005). Cada um compara e grava numa única execução, e todos regravam `deleted`.

| Script | `ARGV` | Efeito |
|---|---|---|
| [apply_state.lua](../../src/NsTech.VehicleCache.Worker/Projection/Scripts/apply_state.lua) | `state`, `updated_at` | troca o estado se `(updated_at, state)` for estritamente maior |
| [apply_delete.lua](../../src/NsTech.VehicleCache.Worker/Projection/Scripts/apply_delete.lua) | `deleted_at` | sobe `deleted_at` e remove a posição com `recorded_at ≤ deleted_at` |
| [apply_position.lua](../../src/NsTech.VehicleCache.Worker/Projection/Scripts/apply_position.lua) | `position_id`, `lat`, `lng`, `recorded_at` | grava os quatro campos se a posição for posterior ao delete e `(recorded_at, position_id)` for estritamente maior |

O hash recebe a string de `ARGV` como veio; `tonumber` só aparece em comparação. O desempate por `state` compara byte a byte com `string.byte`.

## Componentes do worker

| Componente | Tipo | Responsabilidade |
|---|---|---|
| `Program` | entrada | host genérico, logs JSON no console, `WorkerOptions`, registro do `ProjectionWorker` e do `ValkeyCacheWriter` |
| `WorkerOptions` | record de opções | endereço do Kafka, group, nomes dos tópicos, `TopicMetadataRefreshIntervalMs`, endereço do Valkey |
| `CdcEventParser` | classe estática, pura | `CacheCommand? Parse(string topic, string? value)`: `null` para o que a projeção ignora (tombstone; `u` e `d` em `positions`); lança exceção para tudo fora da seção de eventos |
| `Timestamps` | classe estática, pura | `long ToUnixMicros(string iso)`, com o formato estrito da seção de eventos |
| `CacheCommand` | records | `ApplyState(VehicleId, State, UpdatedAt)`, `ApplyDelete(VehicleId, DeletedAt)`, `ApplyPosition(VehicleId, PositionId, Lat, Lng, RecordedAt)`; `Lat` e `Lng` são `string` (token bruto); carimbos e id são `long` |
| `ICacheWriter` | interface | `Task ApplyAsync(CacheCommand command, CancellationToken ct)`. É a fronteira do escritor do Valkey e a única costura de teste do laço (AC-16, ADR-0003): uma implementação de produção, e a interface existe por esse teste |
| `ValkeyCacheWriter` | `ICacheWriter` | converte o comando em `KEYS`/`ARGV` (carimbos com `ToString(CultureInfo.InvariantCulture)`) e executa o script do tipo |
| `ProjectionWorker` | `BackgroundService` | o laço de consumo abaixo |

Laço do `ProjectionWorker`, uma mensagem por vez (ADR-0003):

1. `Consume(stoppingToken)`. Um `ConsumeException` não fatal (por exemplo, tópico que ainda não existe) gera um log e um novo `Consume`.
2. `CdcEventParser.Parse`. Se vier `null`, `StoreOffset` e volta ao passo 1; se o registro não era um tombstone, antes disso um log de aviso.
3. `ICacheWriter.ApplyAsync`, depois `StoreOffset`.
4. Qualquer exceção nos passos 2 e 3, ou um erro fatal do cliente:
   - log com tópico, partição, offset e erro;
   - `Environment.ExitCode = 1`;
   - `StopApplication()`;
   - o offset não é armazenado.
5. No shutdown, `Close()`: com o auto-commit, o cliente confirma os offsets armazenados.

## Configuração

### Worker

Configuração, com o binding padrão do .NET (`Seção__Chave`). O `deploy/k8s/worker.yaml` define só `Kafka__BootstrapServers` e `Valkey__Endpoint`; os outros valores vêm do `appsettings.json` da imagem:

| Variável | Valor no cluster |
|---|---|
| `Kafka__BootstrapServers` | `kafka.fleetcore.svc.cluster.local:9092` |
| `Kafka__GroupId` | `vehicle-cache` |
| `Kafka__VehiclesTopic` / `Kafka__PositionsTopic` | `fleet.public.vehicles` / `fleet.public.positions` (ADR-0004) |
| `Kafka__TopicMetadataRefreshIntervalMs` | `5000` (ADR-0003); medição em [Evidências](#evidências-de-verificação) |
| `Valkey__Endpoint` | `valkey.fleetcore.svc.cluster.local:6379` |

Fixados no código, porque mudá-los quebra uma invariante (ADR-0003):

- `EnableAutoOffsetStore=false`;
- `EnableAutoCommit=true`;
- `AutoOffsetReset=Earliest`.

O worker não tem nenhuma configuração de PostgreSQL (AC-06).

### Writers

Linha de comando:

- `replay <arquivo.jsonl>`;
- `run --seed <n> --positions-per-second <r> [--vehicles <n>] [--count <n>] [--out-of-order-positions] [--duplicate-positions]`.

No cluster, o modo `run` é chamado por `just load [taxa] [total] [seed]`, que não faz parte do `just e2e`. Padrões da app: `--vehicles 10`, `--count 0`. Linha de comando inválida sai com código 2, antes de abrir conexão. SIGTERM ou SIGINT no modo `run` encerra o laço, imprime a linha de estatísticas e sai com 0.

Variáveis de ambiente: `Postgres__Host` (aceita `host:porta`), `Postgres__Database` (`fleet`), `Postgres__Username` (`writer`) e `Postgres__Password` (do Secret). A connection string é montada com `NpgsqlConnectionStringBuilder` e nunca vai para o log.

**Arquivo de replay:** JSON Lines, uma operação por linha:

```json
{"op":"insert_vehicle","vehicle_id":"v-01","state":"REGISTERED","updated_at":"2026-12-07T10:00:00Z"}
{"op":"update_vehicle","vehicle_id":"v-01","state":"ACTIVE","updated_at":"2026-12-07T10:10:00Z"}
{"op":"delete_vehicle","vehicle_id":"v-04","deleted_at":"2026-12-07T10:13:00Z"}
{"op":"insert_position","vehicle_id":"v-01","lat":-23.56,"lng":-46.64,"recorded_at":"2026-12-07T10:10:00Z"}
```

Os comandos SQL são os do contrato do ADR-0001 (update condicional; delete com o `UPDATE` prévio na mesma transação) e o insert de posição. Um `update_vehicle` com `"bypass_guard":true` omite a cláusula `updated_at < @updated_at`: é a injeção de update fora de ordem que chega ao CDC (case §2.1). A última linha do log é um objeto JSON `{"operations":n,"refusedUpdates":n,"refusedDeletes":n}`, que o `just e2e` lê com `jq`.

**Gerador do modo `run`** (só posições). É uma função pura, `IEnumerable<PositionInsert> Generate(GeneratorOptions)`, com `System.Random(seed)`:

- uma posição por passo, para um veículo sorteado entre `v-0001`…`v-<n>`;
- `recorded_at` de um relógio lógico que começa em `2026-01-01T00:00:00Z` e avança 1 s por passo;
- `--out-of-order-positions`: 10 % das posições com `recorded_at` de 1 a 30 s antes do relógio;
- `--duplicate-positions`: 5 % das posições repetem a anterior, campo a campo.

O laço espera `1/r` s entre inserts; `--count` limita o número de posições, e o padrão (`0`) roda até ser interrompido.

### Cluster

| Item | Valor |
|---|---|
| cluster kind / nó | `fleetcore` / `fleetcore-control-plane` |
| namespace dos dados | `fleetcore` (PostgreSQL, Kafka, Connect, Valkey, worker, jobs dos writers), recriado pelo `just e2e` |
| Secret | `fleetcore-credentials`: `postgres-password`, `debezium-password`, `writer-password` (`openssl rand -hex 16`), criado se não existir |
| PostgreSQL | StatefulSet, `-c wal_level=logical`, banco `fleet`, `deploy/postgres/init.sh` montado em `/docker-entrypoint-initdb.d`, PVC de 1 Gi |
| Kafka | StatefulSet KRaft de um nó, `CLUSTER_ID` fixo, PVC de 1 Gi, `KAFKA_GROUP_INITIAL_REBALANCE_DELAY_MS=0` |
| Connect | Deployment; `CONNECT_CONFIG_PROVIDERS=env`; `DEBEZIUM_PASSWORD` do Secret; connector `fleet` registrado por `PUT /connectors/fleet/config` com `deploy/connector/fleet.json` |
| Valkey | StatefulSet, `--appendonly yes --appendfsync always --maxmemory 256mb --maxmemory-policy noeviction`, PVC de 1 Gi |
| worker | Deployment com 1 réplica, estratégia `Recreate`; um init container espera o Valkey responder ao `ping` antes de o worker iniciar |
| writers | Job por fase (`backoffLimit: 0`), gerado de `deploy/k8s/writers-job.yaml` pela receita; os arquivos do cenário vão por ConfigMap (`e2e-scenario`) criado a partir de `e2e/scenario/` |
| todos os pods | `enableServiceLinks: false`, processo sem root (`runAsNonRoot` com uid numérico), imagens com tag fixa |

### Versões fixadas

As imagens e as ferramentas vêm do spike de 2026-12-07. As versões dos pacotes NuGet e das imagens .NET foram fixadas no passo 1: a última estável em 2026-12-07.

| Item | Versão | Onde |
|---|---|---|
| PostgreSQL | `postgres:17.12` | manifest |
| Kafka | `apache/kafka:4.3.2` | manifest e Testcontainers |
| Debezium Connect | `quay.io/debezium/connect:3.7.1.Final` | manifest |
| Valkey | `valkey/valkey:8.1.12` | manifest e Testcontainers |
| nó kind | `kindest/node:v1.37.0@sha256:a1ed56cfb0e7b93589bdf97c8cd566405a265939e3620fc4f5de89adff580ae5` | `kind create cluster --image` |
| devenv / nixpkgs | 2.4.0 / `cachix/devenv-nixpkgs/rolling`, travado pelo `devenv.lock` | host / devenv |
| kind, kubectl, devspace | 0.33.0, 1.37.2, 6.3.21 | devenv |
| just | 1.59.0 (versão testada; pré-requisito do host) | host |
| .NET SDK e imagens base `mcr.microsoft.com/dotnet/{sdk,runtime}` | SDK 10.0.404 no Windows (passo 1) e 10.0.403 no devenv (o do nixpkgs travado, passo 5); imagens `sdk:10.0.404` e `runtime:10.0.15` | devenv, Dockerfiles |
| `Confluent.Kafka`, `StackExchange.Redis`, `Microsoft.Extensions.Hosting` | 2.16.0, 3.5.0, 10.0.15 | csproj do worker |
| `Npgsql` | 11.0.0 | csproj dos writers |
| `xunit.v3`, `Testcontainers` | 4.0.4, 4.17.0 | csproj dos testes |

## Decisões de implementação

O case pede ADR para a projeção e para as escolhas de PostgreSQL, Debezium, Kafka, Valkey e bibliotecas (ADR-0001 a 0005). As decisões abaixo ficam aqui.

### Topologia do worker (D-19)

Um processo, um `BackgroundService` e um consumidor no group `vehicle-cache`, inscrito nos dois tópicos, uma mensagem por vez. Como a projeção não depende de ordem, não há o que sincronizar entre os tópicos.

- **Descartados:** um consumidor por tópico (dois laços para coordenar no shutdown) e processamento paralelo ou em lote (sem medição que o peça).
- **Limite:** um round trip ao Valkey por mensagem. Várias réplicas continuam possíveis, porque a escrita condicional é atômica.

### Ambiente (D-17)

- O `just up` cria o cluster kind `fleetcore`, com kubeconfig próprio em `.devenv/kubeconfig`: nada depende de como a máquina foi configurada, e o `~/.kube/config` não é tocado.
- O devenv fixa as CLIs. O `just` fica no host, porque o case manda rodar `just up` numa shell comum, e cada receita roda dentro do `devenv shell`.
- O devspace constrói as imagens, carrega no nó e aplica manifests simples, sem Helm.
- Os componentes de dados ficam num namespace que o `just e2e` apaga e recria; o cluster e as imagens permanecem.
- **Descartados:** exigir um cluster existente, k3d (equivalente) e fornecer o `just` só pelo devenv.
- **Limite:** o Docker precisa de memória para o nó inteiro, e a primeira execução baixa o ambiente e as imagens.

### Mock writers (D-21)

Uma app console com os dois writers e dois modos: `run` (posições, com seed e taxa) e `replay` (as duas tabelas, de um arquivo JSONL). Detalhes em [Writers](#writers).

- **Por que uma app:** uma imagem só, e a intercalação exata entre as tabelas, que o e2e precisa, é trivial num arquivo único.
- **Descartados:** duas apps e um gerador contínuo de veículos (o case pede taxa só ao writer de posições).
- **Limite:** o writer de veículos só executa sequências fixas.

### Verificação ponta a ponta (D-18)

- Cenário fixo em três fases, com espera de convergência entre elas: "chegou depois" vira fato. Sem a barreira, um `SET` cego poderia passar por sorte.
- View esperada calculada à mão e versionada, nunca gerada pela execução. Compara todos os campos, menos `position_id`.
- Leitor em bash com `valkey-cli`, sem um projeto a mais.
- O writer informa os updates recusados, e o e2e exige que sejam mais que zero.
- Cada execução recria o namespace dos dados. Nunca `TRUNCATE`: o Debezium o ignora por padrão, e o cache não seria limpo.
- O restart é provado pelo TB-07, com os pontos exatos de queda, e não por um kill no e2e.
- **Descartados:** golden gerado pelo próprio sistema (tautologia) e oráculo lido do PostgreSQL (o banco não guarda `deleted_at`).
- **Limite:** um cenário pequeno não exercita volume. O estado velho só chega ao log por injeção fora do contrato ([ADR-0001](../adr/0001-ordering-and-idempotency.md)).

### Observabilidade (D-22)

Logs JSON no console, com tópico, partição e offset em todo erro, sem segredos. O lag é medido pelo `kafka-consumer-groups.sh`. Sem endpoint de health nem métricas: não há leitor, e o processo que morre já é o sinal para o Kubernetes.

- **Limite:** um worker travado, que não morre nem consome, só aparece pelo lag.

## Testes

Os comportamentos são os oito do case §3.3, mais o snapshot → streaming do case §2.2. Os marcados com ★ são os críticos (Q-13) e têm teste automatizado visto falhar contra o defeito da última coluna (AC-05). O documento de Test Behaviors escreve o Given/When/Then de cada id.

| TB | Comportamento | Testes | Defeito a injetar |
|---|---|---|---|
| TB-01 | atualização de estado refletida | `StateScriptTests`; e2e | script de estado que não grava |
| TB-02 | nova posição refletida | `PositionScriptTests`; e2e | script de posição que não grava |
| TB-03 ★ | posição ou estado antigo ignorado (HC-01, HC-02), inclusive nos empates (por `position_id`, por `state`) e em qualquer ordem de chegada (AC-15) | `PositionScriptTests`, `StateScriptTests`, `ProjectionPropertyTests`; e2e (`v-01` para a posição, `v-05` para o estado) | script sem comparação de versão |
| TB-04 ★ | evento duplicado sem efeito: tipo A (mesmo evento de novo, HC-03a/b) deixa o `HGETALL` inteiro igual; tipo B (insert duplicado, HC-04) deixa os campos visíveis iguais aos de um insert único | `*ScriptTests`, `ProjectionPropertyTests`; e2e (fase 2 e reconsumo A = B) | campo derivado do processamento no hash |
| TB-05 ★ | delete/tombstone: `deleted=1` com o último estado; posição com `recorded_at ≤ deleted_at` removida inteira; posição posterior gravada com `deleted=1` (Q-14); reinserção (AC-23); tombstone ignorado | `DeleteScriptTests`, `PositionScriptTests`, `CdcEventParserTests`; e2e (`v-04`, `v-07`) | remoção parcial da posição; posição sem o filtro do delete |
| TB-06 ★ | posição antes do veículo (HC-05): só posição com `deleted=0` (ou `deleted=1` com delete anterior), depois a junção | `PositionScriptTests`; e2e (`v-06`) | descartar a posição sem estado |
| TB-07 ★ | restart no meio do stream sem perda (AC-16, HC-08) | `ProjectionWorkerTests` | `StoreOffset` antes do efeito |
| TB-08 ★ | replay do offset 0 reconstrói o cache idêntico (A = C, AC-03) e reconsumo sem esvaziar não muda nada (A = B, AC-17) | e2e (`replay.sh`) | campo derivado do processamento; pular o reset de offsets |
| TB-09 | snapshot → streaming: `op=r` velho depois de streaming novo (HC-07) e a sequência do HC-07b (AC-22) | `SnapshotTransitionTests`; e2e (fase 0) | versão tirada de `source.lsn` ou `ts_ms` |

**Testes de apoio, sem id de TB.** Cada um protege uma regra de que os TBs dependem:

| Teste | Protege | Defeito a injetar |
|---|---|---|
| `TimestampsTests` | fração variável (`:00Z`, `:00.5Z`, `:00.123456Z`) | descartar a fração |
| `CdcEventParserTests` | as seis fixtures viram o comando esperado, com `lat` como texto bruto; evento inválido lança | converter `lat` para `double` |
| `CdcEventParserTests`, `ProjectionWorkerTests` | `u` e `d` em `positions` e o tombstone não param o worker, e o offset avança (ADR-0004) | tratar `u` e `d` em `positions` como erro |
| `*ScriptTests` | carimbo de 16 dígitos gravado sem perda | gravar `tostring(tonumber(ARGV))` |
| `ScenarioGeneratorTests` | mesma seed, mesma sequência; flags ligadas e desligadas (AC-18, AC-19) | carimbo do relógio; flag sem efeito |

**Níveis.**

- **Unitário:** `TimestampsTests`, `CdcEventParserTests` e `ScenarioGeneratorTests`.
- **Integração, contra Valkey real:** `*ScriptTests`, `ProjectionPropertyTests` e `SnapshotTransitionTests`.
- **Integração, contra Kafka e Valkey reais:** `ProjectionWorkerTests`.
- **Ponta a ponta:** o e2e.
- **Separação:** os testes de integração levam o trait `Category=Integration`.

**Teste de propriedade (AC-15).** É a prova de que o resultado não depende da intercalação dos tópicos, o caso que o case aponta como o mais difícil (§4, "out-of-order cross-stream merges"):

- **Geração:** feito à mão, sem biblioteca, com `System.Random` de seed fixa, impressa quando o teste falha. São 200 históricos de 1 a 3 veículos, com carimbos num intervalo pequeno, para forçar empates.
- **Execução:** cada histórico é aplicado em 5 permutações, com 30 % dos eventos repetidos.
- **Asserção:** cada resultado é comparado com o `ReferenceProjection`, o modelo em C# da simulação do ADR-0001, que fica no projeto de teste.

**Testcontainers** é uma dependência relevante sem ADR próprio:

- **Por que é necessário:** a regra de ordenação vive em Lua e só é provada num Valkey real (ADR-0001), e o AC-16 exige o laço real contra um Kafka real (ADR-0003).
- **Alternativas descartadas:** fakes em memória não executam o Lua nem o consumer group; o cluster kind é lento e compartilhado entre os testes.
- **Custo:** Docker, que já é pré-requisito.

### Rastreabilidade

| Requisito | Decisão | TB | Teste |
|---|---|---|---|
| FR-01 consumir os dois tópicos | 0004, SPEC | TB-01, TB-02 | `ProjectionWorkerTests`, e2e |
| FR-02 estado atual | 0001, 0002 | TB-01, TB-03 | `StateScriptTests`, e2e |
| FR-03 posição mais recente | 0001, 0002 | TB-02, TB-03 | `PositionScriptTests`, e2e |
| FR-04 um round trip, sem cálculo | 0002 | TB-01, TB-02 | e2e (`export-cache.sh` lê com `HGETALL`) |
| FR-05 nada velho sobrescreve novo | 0001 | TB-03 | `*ScriptTests`, `ProjectionPropertyTests`, e2e |
| FR-06 idempotência | 0001 | TB-04, TB-08 | `*ScriptTests`, `ProjectionPropertyTests`, e2e |
| FR-07 delete e tombstone | 0002, 0004 | TB-05 | `DeleteScriptTests`, `CdcEventParserTests`, e2e |
| FR-08 posição antes do veículo | 0002 | TB-06 | `PositionScriptTests`, e2e |
| FR-09 snapshot → streaming | 0003 | TB-09 | `SnapshotTransitionTests`, e2e (fase 0) |
| FR-10 restart sem perda | 0003 | TB-07 | `ProjectionWorkerTests` |
| FR-11 replay idêntico | 0003 | TB-08 | e2e |
| FR-12 taxa configurável | SPEC | não é comportamento do cache | `just load`; execução manual com duas taxas, em [Evidências](#evidências-de-verificação) (AC-20) |
| FR-13 sequência determinística | SPEC | não é comportamento do cache | `ScenarioGeneratorTests`; arquivos de replay do e2e |
| FR-14 `recordedAt` fora de ordem, duplicata | SPEC | TB-03, TB-04 | `ScenarioGeneratorTests`, e2e |
| FR-15 insert, update, delete de veículo | 0001, SPEC | TB-01, TB-05 | e2e |
| FR-16 replay e update fora de ordem | 0001, SPEC | TB-03 | e2e (`refusedUpdates > 0`; estado velho de `v-05` no banco e fora do cache) |
| FR-17 `wal_level=logical`, só as duas tabelas | 0004 | não é comportamento do cache | configuração versionada; conferida no spike |
| FR-18 `just up` | 0004, SPEC | não é comportamento do cache | `just up` num clone limpo (AC-01) |
| FR-19 `just e2e` | SPEC | TB-01 a TB-06, TB-08, TB-09 | `just e2e` num clone limpo (AC-01) |
| C-01 / AC-06, C-02 / AC-07 | SPEC | não é comportamento do cache | revisão dos csproj |

## Cenário do `just e2e`

Data de todos os carimbos: 2026-12-07, UTC. As coordenadas não têm zero à direita, para que o texto emitido pelo Debezium seja o mesmo escrito no arquivo. O golden `e2e/expected-view.tsv` é a tabela "view esperada" convertida para linhas `chave<TAB>campo<TAB>valor`, ordenadas com `LC_ALL=C`, sem `position_id`, com os carimbos em microssegundos (10:00:00Z = `1796637600000000`; cada minuto soma `60000000`).

| Fase | Operações (em ordem) | Exercita |
|---|---|---|
| 0, antes do connector | insert `v-01` REGISTERED 10:00; pos `v-01` (-23.55, -46.63) 10:01; insert `v-02` REGISTERED 10:00; pos `v-02` (-22.91, -43.17) 10:01; insert `v-03` ACTIVE 10:00; insert `v-04` ACTIVE 10:00; pos `v-04` (-19.92, -43.94) 10:02; insert `v-05` REGISTERED 10:00; insert `v-07` ACTIVE 10:00; pos `v-07` (-15.7, -47.9) 10:03; sentinela `s-0` ACTIVE 10:05 + pos (0.5, 0.5) 10:05 | snapshot (`op=r`) |
| 1, novos | pos `v-01` (-23.56, -46.64) 10:10; update `v-01` ACTIVE 10:10; pos `v-06` (-25.43, -49.27) 10:12; update `v-02` ACTIVE 10:11; update `v-02` DECOMMISSIONED 10:12; update `v-05` IDLE 10:11; delete `v-04` 10:13; delete `v-07` 10:13; sentinela `s-1` ACTIVE 10:20 + pos (1.5, 1.5) 10:20 | estado e posição novos, posição antes do veículo, `DECOMMISSIONED`, delete de veículos com posição |
| 2, atrasados | pos `v-01` (-23.4, -46.5) 10:05; pos `v-04` (-19.95, -43.95) 10:15; pos `v-07` (-15.78, -47.93) 10:09; insert `v-06` REGISTERED 10:14; pos `v-02` (-22.95, -43.21) 10:16 duas vezes; update `v-05` ACTIVE 10:05; update `v-05` MAINTENANCE 10:06 sem a cláusula; sentinela `s-2` ACTIVE 10:30 + pos (2.5, 2.5) 10:30 | posição velha, posição antes e depois do delete, junção, insert duplicado, update recusado (`refusedUpdates=1`), estado velho entregue ao worker |

View esperada:

| Chave | `state` | `updated_at` | `deleted_at` | `deleted` | `lat`, `lng` | `recorded_at` |
|---|---|---|---|---|---|---|
| `vehicle:v-01` | ACTIVE | 10:10 | — | 0 | -23.56, -46.64 | 10:10 |
| `vehicle:v-02` | DECOMMISSIONED | 10:12 | — | 0 | -22.95, -43.21 | 10:16 |
| `vehicle:v-03` | ACTIVE | 10:00 | — | 0 | — | — |
| `vehicle:v-04` | ACTIVE | 10:13 | 10:13 | 1 | -19.95, -43.95 | 10:15 |
| `vehicle:v-05` | IDLE | 10:11 | — | 0 | — | — |
| `vehicle:v-06` | REGISTERED | 10:14 | — | 0 | -25.43, -49.27 | 10:12 |
| `vehicle:v-07` | ACTIVE | 10:13 | 10:13 | 1 | — | — |
| `vehicle:s-0` | ACTIVE | 10:05 | — | 0 | 0.5, 0.5 | 10:05 |
| `vehicle:s-1` | ACTIVE | 10:20 | — | 0 | 1.5, 1.5 | 10:20 |
| `vehicle:s-2` | ACTIVE | 10:30 | — | 0 | 2.5, 2.5 | 10:30 |

Pontos do cálculo que não são óbvios:

- **`v-04` e `v-07`, o empate do delete:** o `UPDATE` prévio do delete gera um `op=u` com `updated_at` 10:13 e o estado inalterado, e o `op=d` traz o mesmo 10:13. No empate, o delete vence: `deleted=1`.
- **`v-04`, posição depois do delete:** a posição de 10:02 sai no delete, e a de 10:15 entra depois dele.
- **`v-07`, posição só antes do delete:** a posição de 10:03 sai no delete e a de 10:09 nunca entra. É o veículo que pega a remoção parcial e a falta do filtro do delete.
- **`v-01`:** a posição de 10:05 chega depois da de 10:10 já aplicada (barreira da fase 1). É o caso que pega o `SET` cego.
- **`v-05`:** o banco recusa o update de 10:05 e nenhum evento é gerado. O de 10:06 omite a cláusula: o banco passa a dizer `MAINTENANCE`, o evento chega ao worker depois do `IDLE` de 10:11, na mesma partição, e o cache continua `IDLE`. É o caso que pega o `SET` cego do estado.

**Sequência do `just e2e`:**

1. `_cluster`, que cria o cluster kind se ele não existir, e `_images`, que constrói o worker e os writers e os carrega no nó.
2. Recriar o namespace `fleetcore`, o Secret e o deploy, sem o connector. Esperar os rollouts de PostgreSQL, Kafka, Connect, Valkey e worker.
3. Fase 0. Cada fase roda num Job, e a falha do Job derruba o e2e.
4. Registrar o connector e esperar `RUNNING/RUNNING`.
5. `wait-converged.sh s-0`.
6. Fase 1, depois `wait-converged.sh s-1`.
7. Fase 2, depois `wait-converged.sh s-2`. Conferir `refusedUpdates > 0` e que a linha de `v-05` ficou `MAINTENANCE` no banco.
8. `export-cache.sh --without-position-id`, comparado com o golden por `diff`.
9. `replay.sh`, as etapas 2 a 4 do ADR-0003:
   - parar o worker (`--replicas=0` e esperar o pod sumir) e exportar A;
   - resetar os offsets e conferir que estão no início do log; subir o worker, convergir, parar e exportar B; exigir A = B;
   - apagar `vehicle:*` e conferir que o `SCAN` volta vazio; resetar, conferir, subir, convergir, parar e exportar C; exigir A = C.

   Cada conferência que falha imprime o próprio nome.

`wait-converged.sh` desiste em 180 s com código diferente de zero (critério no ADR-0003); `export-cache.sh` lê com `SCAN` e um `HGETALL` por chave e ordena com `LC_ALL=C`.

## Plano de implementação

Cada passo segue TDD, quando há teste:

1. O teste é escrito e visto falhar pelo motivo certo.
2. A implementação mínima o faz passar.
3. O defeito da tabela de testes é injetado, o teste acusa, e o defeito é revertido.

O passo termina com `dotnet build` sem warnings e `dotnet test` aprovado.

| Passo | Entrega | TB | Como verificar |
|---|---|---|---|
| 0 | RFC, ADRs, SPEC, Test Behaviors | — | revisão |
| 1 | solution, `Directory.Build.props`, os quatro projetos | — | `dotnet build` sem warnings; warning injetado derruba o build |
| 2 | scripts Lua, `CacheCommand`, `ICacheWriter`, `ValkeyCacheWriter`, `ReferenceProjection`, testes de script e de propriedade | 01–06 | testes de integração; os defeitos da tabela acusam |
| 3 | `Timestamps`, `CdcEventParser`, `ProjectionWorker`, `Program`, Dockerfile do worker | 05, 07, 09 | testes do parser com as fixtures, `SnapshotTransitionTests`, `ProjectionWorkerTests`; `docker build` |
| 4 | app `Writers` (`run` e `replay`), contrato SQL, Dockerfile | — | `ScenarioGeneratorTests`; `docker build` |
| 5 | `devenv.*`, `justfile` (`up`, `down`, `test`, internas), `devspace.yaml`, manifests, `init.sh`, `fleet.json` | — | `just up` do zero no WSL; connector `RUNNING`; uma linha gravada com `psql` aparece no `HGETALL` |
| 6 | cenário, golden, scripts e receitas `e2e` e `replay`, README, C4 | 01–06, 08, 09 | `just e2e` com código 0 duas vezes seguidas; os [defeitos injetados](#evidências-de-verificação) acusam; clone limpo com `just up` e `just e2e` |

**Dependências:**

- o passo 1 vem antes de todos;
- o passo 3 usa o `ICacheWriter` do passo 2;
- o passo 4 é independente dos passos 2 e 3;
- o passo 5 precisa das imagens dos passos 3 e 4;
- o passo 6 depende de todos.

### Evidências de verificação

| O que | Resultado observado |
|---|---|
| `just e2e` | código 0 em duas execuções seguidas (3 min 17 s e 2 min 49 s); replay A = B = C |
| reinícios do worker no `just up` em cluster novo | sem o init container, 4 (`RedisConnectionException`, com a imagem do Valkey ainda sendo baixada); com ele, nenhum, e o `just e2e` seguinte passou |
| só os arquivos versionados, em pasta nova no WSL, em cluster kind novo | `just up` (183 s) e `just e2e` (167 s) com código 0; num clone Git novo, o `just e2e` sozinho, sem `up` antes, também (345 s), com o nó baixando as imagens do zero. O Nix store e o cache de build do Docker já existiam: uma máquina sem nada disso não foi testada |
| `just up` e `just e2e` repetidos sobre o ambiente sujo pelas sondagens | código 0 (149 s e 161 s) |
| `dotnet restore`, `build` e `test` no Linux (SDK 10.0.403) | build sem avisos e 67 testes aprovados |
| `kill -9` no processo do worker com 2000 posições a 100/s | saiu com 137, o pod reiniciou, convergiu, e o replay deu A = B = C |
| `valkey-0` apagado à força durante a carga | o worker saiu com 1 e reiniciou; as 21 chaves se mantiveram; A = B = C |
| Connect e Kafka apagados à força durante a carga | convergiu; A = B = C; 5516 linhas em `positions` e 5516 registros no tópico |
| `SCRIPT FLUSH` com o worker de pé | o evento seguinte foi aplicado, sem restart |
| tombstones no `just e2e` | 2 tombstones no tópico de `vehicles`, um por delete; ignorados, sem restart |
| estado velho entregue pelo CDC no `just e2e` | o tópico tem `MAINTENANCE 10:06` depois de `IDLE 10:11`; o cache continuou `IDLE` |
| `writer` tentando `UPDATE` e `DELETE` em `positions` | `permission denied for table positions` |
| `vehicle_id` vazio, `infinity`, `-infinity`, data a.C. e ano 10000 | recusados pelos `CHECK`, nas duas tabelas |
| carimbos nos limites aceitos (`0001-01-01` e `9999-12-31 23:59:59.999999`) | projetados, sem restart |
| `UPDATE` e `DELETE` em `positions` como superusuário | dois avisos `positions are insert-only`, nenhum restart, a posição continuou no cache; o `just replay` seguinte deu A = B = C |
| memória do nó kind com o ambiente de pé | cerca de 3 GiB |
| imagens fixadas | todas publicam `linux/amd64` e `linux/arm64`; arm64 não foi executado |
| `just up` do zero | connector `RUNNING/RUNNING` em 2 min 24 s, com o `devenv shell` já avaliado e as imagens de Kafka e Valkey carregadas antes no nó |
| processos sem root | `id -u` nos pods: 999, 999, 1000, 1001, 1654 |
| AC-18, mesma seed | duas execuções gravaram linhas idênticas (mesmo md5) |
| AC-20, duas taxas | 20 posições a 5/s e 80 a 20/s levaram 6,75 s e 6,91 s, dos quais ~2,8 s são a partida do processo |
| `TopicMetadataRefreshIntervalMs=5000` | com o worker de pé antes dos tópicos, o primeiro evento foi aplicado entre 0,03 s e 1,96 s depois da criação deles |
| `just load` e `just load 100 200` | 200 posições cada, código 0; o `just replay` seguinte deu A = B = C |

**Defeitos injetados**, um por vez, cada um revertido depois:

| Defeito | O que acusou |
|---|---|
| valor errado no golden (`v-03`) | `view = golden` |
| posição sem o filtro do delete | `view = golden` (`v-07`) |
| delete que remove só `lat` e `lng` | `view = golden` (`v-07`) |
| `SET` cego da posição | `view = golden` (`v-01`, `v-07`) |
| writer sem o update velho | `refusedUpdates > 0 in phase 2` |
| estado gravado sem comparar a versão (`apply_state.lua`) | `view = golden` (`v-05`) |
| reset de offsets pulado | `offsets at the start of the log after reset` |
| `processed_at` regravado a cada evento | `A = B` |
| `processed_at` gravado só se ausente | `A = C` (o `A = B` passa) |
| `StoreOffset` antes do `ApplyAsync` | TB-07: o offset confirmado vira N nos dois pontos de queda |
| gerador com carimbo do relógio, ou flag sem efeito | `ScenarioGeneratorTests` |
| `u` e `d` em `positions` tratados como erro | `CdcEventParserTests` (os dois casos) e `ProjectionWorkerTests` (o worker para no registro) |

### Limitações observadas

- **Valkey indisponível quando o processo inicia:** o init container cobre a criação do pod, não o reinício do container. A conexão é aberta na factory do DI, fora do caminho de erro do ADR-0003. O host registra `Hosting failed to start` em JSON, a exceção não é tratada e o Kubernetes reinicia o processo até o Valkey aceitar conexão. O código de saída é 139 porque o processo é o PID 1 do container; a mesma imagem com `docker run --init` sai com 134 (abort).
- **`UPDATE` e `DELETE` em `positions` não chegam ao cache** ([ADR-0004](../adr/0004-source-and-cdc.md#onde-esta-decisão-quebra)): o worker os ignora com um aviso. O `init.sh` só roda num volume vazio, então mudança de schema pede o namespace recriado (`just e2e` recria).
- **Delete com carimbo mais velho que a linha:** a linha é apagada mesmo assim ([ADR-0001](../adr/0001-ordering-and-idempotency.md#onde-esta-decisão-quebra)).
- **`just up` sobre um cluster que já roda** carrega a imagem nova no nó, mas não reinicia o worker (tag fixa). O `just e2e` não sofre disso, porque recria o namespace.

## Cortes deliberados

| Corte | Motivo | Com mais tempo |
|---|---|---|
| repetição com backoff dentro do worker | o restart dá o mesmo resultado com menos código (ADR-0003) | backoff no processo e handler de partições perdidas |
| kill do worker no e2e | não escolhe o ponto da queda; o restart é provado pelo AC-16 | kill no meio da carga, com fase gravada com o worker fora |
| conferência da configuração dos tópicos e do Valkey no e2e | a configuração é versionada e foi conferida no spike | conferência automática no `just e2e` |
| gerador de veículos no modo `run` | o case pede taxa e injeções só ao writer de posições | geração contínua de veículos |
| testes dedicados do contrato SQL e da taxa dos writers | o e2e exercita o contrato; a taxa é um parâmetro | testes com PostgreSQL em Testcontainers |
| CI | o case não pede; `just test` e `just e2e` verificam localmente | pipeline com build, testes e e2e em kind |
| endpoint de health, métricas, resumo no log | sem leitor | métricas de lag em Prometheus |
| várias réplicas do worker | não pedido (Q-11); o desenho não as impede | réplicas = partições, com teste de rebalance |
| DLQ e pular evento venenoso | buraco silencioso na view (ADR-0003) | ferramenta para avançar o offset conscientemente |
| schema registry, Helm, operadores, snapshot incremental | uma instância de cada, schema fixo, banco pequeno | conforme a produção pedir |
| Valkey sem senha e sem TLS | acessível só dentro do namespace do cluster local | `requirepass` vindo do Secret |
| reinserção no e2e | coberta pelo TB-05 (AC-23) | fase extra no cenário |
