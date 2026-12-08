# RFC-0001: cache de veículos orientado a CDC — problema, requisitos e decisões a tomar

| Campo | Valor |
|---|---|
| Status | Aprovado em 2026-12-06 |
| Data | 2026-12-06 |
| Fonte | Desafio técnico "CDC-Driven Vehicle Cache (.NET 10 Worker)", citado abaixo como **case §n** |
| Decide | nada — enquadra o problema e lista as decisões, registradas em cinco ADRs por tema e na SPEC |

## 1. Problema

Um sistema de frota grava `vehicles` (estado mutável, pode ser deletado) e `positions` (apenas insert, alta frequência) no PostgreSQL. UIs de rastreamento, alertas e regras de risco precisam de uma resposta de baixa latência por veículo: **onde ele está agora e em que estado está?** Ler o banco operacional não escala e acopla todo leitor a ele (case §1).

A arquitetura-alvo é um **read model materializado**: o Debezium captura as duas tabelas para o Kafka, e um worker .NET 10 projeta os dois streams, particionados de forma independente, em uma view por veículo no Valkey. O worker aprende tudo pelo CDC e nunca consulta o banco. O cache precisa ser **autorreparável**: o replay do stream CDC desde o início reconstrói um cache idêntico (case §1).

A dificuldade é a correção, não a integração: entrega fora de ordem, reentrega at-least-once, a corrida entre streams, a transição snapshot→stream e os deletes (case §1).

## 2. Escopo

**Dentro do escopo:** o worker, os dois mock writers, um ambiente Kubernetes reproduzível conduzido por `just` e os documentos do case §3.

**Fora do escopo** (não pedidos pelo case):
- qualquer API REST, UI ou serviço leitor além do que o "leitor do cache" do C4 exige (ver Q-08, D-18);
- autenticação, multi-tenancy, deploy em produção;
- ler ou corrigir dados no PostgreSQL a partir do worker (proibido, case §7);
- validar a máquina de estados do veículo (o case lista os estados só como exemplo, ver Q-05);
- escalar horizontalmente o worker (ver Q-11 e NFR-11);
- metas numéricas de vazão ou latência (o case não dá nenhuma, ver NFR-05).

## 3. Restrições

| ID | Restrição | Fonte |
|---|---|---|
| C-01 | O worker constrói a view **somente** a partir de eventos CDC lidos do Kafka; nunca consulta o banco de origem. | case §1, §2.2, §7 |
| C-02 | Os mock writers escrevem **somente** no PostgreSQL; nunca tocam no Kafka nem no Valkey. | case §2.1 |
| C-03 | Stack: worker .NET 10 (Worker Service / `BackgroundService`), PostgreSQL com logical replication, Debezium sobre Kafka Connect, Kafka, Valkey. | case §6 |
| C-04 | Ambiente: `devenv` + `devspace` + `just` em um **cluster Kubernetes local**. | case §3.4, §6 |
| C-05 | As bibliotecas cliente de Kafka e Valkey são de livre escolha, mas precisam ser justificadas em ADR. | case §2.2, §6 |
| C-06 | Diagramas em Mermaid, no repositório. | case §3.1, §6 |
| C-07 | A submissão é um **PR aberto e não mesclado** para a branch principal do repositório da solução, seguido de um e-mail de notificação. | case §5 |
| C-08 | O que for cortado do escopo é registrado com o motivo. | case §4, §5 |

## 4. Requisitos funcionais

### Worker

| ID | Requisito | Fonte |
|---|---|---|
| FR-01 | Consumir os tópicos CDC de `vehicles` e `positions`. | case §2.2 |
| FR-02 | Manter, por veículo, o seu **estado atual** no Valkey. | case §1 |
| FR-03 | Manter, por veículo, a sua **posição mais recente** (`lat`, `lng`, `recordedAt`) no Valkey. | case §1 |
| FR-04 | Permitir que o leitor obtenha as duas respostas de um veículo no Valkey em um round trip, sem cálculo na leitura (Q-12). Se estado e posição ficarem em chaves separadas, a leitura não é atômica entre os dois, e isso é declarado no D-05. | case §1, §2.3 (ilustrativo) |
| FR-05 | Nunca deixar um estado ou uma posição mais antiga sobrescrever uma mais nova (ordenação por tempo do evento / posição no log). | case §1, §2.2 |
| FR-06 | Ser idempotente: reconsumir os mesmos offsets produz o mesmo cache. | case §2.2 |
| FR-07 | Tratar deletes e tombstones: um veículo deletado é removido ou marcado na view. | case §1, §2.2, §3.3 |
| FR-08 | Tratar uma posição que chega antes de qualquer evento CDC do seu veículo, com uma escolha defendida do que o cache mostra. | case §1, §2.2, §7 |
| FR-09 | Tratar a transição do snapshot inicial do Debezium para o streaming. | case §1, §2.2 |
| FR-10 | Sobreviver a um restart no meio do stream sem perder eventos. | case §3.3 |
| FR-11 | Um replay completo a partir do offset 0 reconstrói um cache **idêntico**. | case §1, §3.3, §7 |

### Mock writers

| ID | Requisito | Fonte |
|---|---|---|
| FR-12 | O writer de posições insere linhas em `positions` a uma **taxa configurável**. | case §2.1 |
| FR-13 | O writer de posições consegue refazer uma **sequência fixa de forma determinística**. | case §2.1 |
| FR-14 | O writer de posições consegue injetar valores de **`recordedAt` fora de ordem** e **inserts duplicados**. | case §2.1 |
| FR-15 | O writer de veículos **insere** veículos, os **atualiza** para provocar transições de estado ao longo do tempo e os **deleta**. | case §2.1 |
| FR-16 | O writer de veículos suporta **replay determinístico** e **updates fora de ordem** injetáveis. | case §2.1 |

### Ambiente

| ID | Requisito | Fonte |
|---|---|---|
| FR-17 | PostgreSQL com logical replication habilitada; o Debezium captura exatamente `vehicles` e `positions`. | case §6 |
| FR-18 | `just up` sobe o ambiente. | case §5 |
| FR-19 | `just e2e` executa: sobe o ambiente → writers → Postgres → Debezium → Kafka → worker → Valkey → asserção de que a view está correta → verificação de reconstrução por replay. | case §3.4 |

## 5. Requisitos não funcionais

| ID | Requisito | Verificado por | Fonte |
|---|---|---|---|
| NFR-01 | **Determinismo:** o cache final depende só dos eventos CDC, não da intercalação entre os tópicos, de reentregas, de tempo ou de relógios locais. | AC-15, AC-03 | case §1, §7 |
| NFR-02 | **Autorreparo:** o cache sempre pode ser reconstruído apenas a partir do Kafka. | AC-03; limites de HC-10 e HC-11 declarados nos ADRs do D-09 e do D-23 (AC-13) | case §1, §7 |
| NFR-03 | **Reprodutibilidade:** `just up` e `just e2e` funcionam a partir de um checkout limpo com **zero passos manuais**. | AC-01 | case §3.4, §4 |
| NFR-04 | **Sem perda de eventos:** processamento at-least-once; uma queda nunca pula um evento. | AC-16 | case §1, §3.3 |
| NFR-05 | **Latência de leitura:** "latência muito baixa" não é quantificada. Critério adotado: o leitor obtém as duas respostas em um round trip (um comando ou um pipeline), sem cálculo na leitura. | revisão da SPEC | case §1 (interpretação) |
| NFR-06 | **Qualidade de código:** .NET 10 limpo, tipado e testado. Este repositório acrescenta: build sem warnings. | AC-11 | case §4; prática do repositório |
| NFR-07 | **Rastreabilidade:** requisitos → ADRs → SPEC → Test Behaviors → testes; o C4 corresponde ao que `just e2e` executa. | AC-08, AC-24 | case §3.1, §4 |
| NFR-08 | **Segurança:** nenhum segredo versionado; credenciais locais geradas ou injetadas. | revisão | prática do repositório |
| NFR-09 | **Portabilidade:** a máquina de quem executa é desconhecida; nada pode depender da máquina do autor. | AC-01 | case §4, §5 |
| NFR-10 | **Defensabilidade:** toda decisão declara suas alternativas, o trade-off aceito e seus limites conhecidos. | AC-13 | case §3.5, §4 |
| NFR-11 | **Escala não bloqueada:** a implantação tem uma réplica, mas nenhuma decisão pode impedir várias (ex.: estado pendente guardado só em memória). | revisão dos ADRs do D-03, D-07 e D-19 | Q-11 |

## 6. Entregáveis

| ID | Entregável | Conteúdo mínimo | Fonte |
|---|---|---|---|
| DEL-01 | Modelo C4 | Context (mock writers, PostgreSQL, Debezium/Kafka, worker, Valkey, um leitor do cache) e Container (worker, Postgres, Kafka + Connect/Debezium, Valkey, apps de mock writers); Component do worker é diferencial | case §3.1 |
| DEL-02 | SPEC + plano de implementação | design do read model, formatos de evento CDC usados, schema de chave/valor do Valkey, responsabilidades dos componentes do worker, sequência do trabalho | case §3.2 |
| DEL-03 | Test Behaviors | Given/When/Then para os oito comportamentos do AC-04; os críticos automatizados (Q-13) | case §3.3 |
| DEL-04 | Ambiente reproduzível | `devenv`, `devspace`, manifests Kubernetes, receitas `just` | case §3.4, §5 |
| DEL-05 | ADR | metadados, contexto, decisão, raciocínio, alternativas e trade-offs de toda decisão marcada "case §3.5" na §10 | case §3.5 |
| DEL-06 | Código | worker .NET 10 e mock writers | case §2, §5 |
| DEL-07 | README | pré-requisitos, `just up`, `just e2e` | case §5 |
| DEL-08 | Pull request | aberto para a main, com descrição | case §5 |
| DEL-09 | E-mail de notificação (enviado pelo autor) | link do PR, acesso ao repositório, o que ler primeiro | case §5 |

## 7. Critérios de aceite

A **barra mínima** do case §4 é AC-01, AC-02 e AC-03.

| ID | Critério (verificável) | Cobre |
|---|---|---|
| AC-01 | A partir de um clone limpo, com apenas os pré-requisitos do README instalados, `just up` seguido de `just e2e` funciona sem nenhum passo manual. | FR-18, FR-19, NFR-03, NFR-09 |
| AC-02 | `just e2e` termina com código 0 **somente se** a view no Valkey, lida como um leitor leria (um round trip por veículo, Q-12), for igual à view esperada depois de uma execução que inclui eventos duplicados e fora de ordem; qualquer divergência termina com código diferente de zero. | FR-01, FR-02, FR-03, FR-04, FR-05, FR-06, FR-19 |
| AC-03 | `just e2e` reconstrói o cache a partir do offset 0 (procedimento decidido no D-09) e termina com código 0 **somente se** o cache reconstruído for idêntico ao anterior (igualdade conforme a Q-09). | FR-11, NFR-02 |
| AC-04 | O documento de Test Behaviors cobre, em Given/When/Then: atualização de estado refletida; nova posição refletida; posição/estado antigo ignorado; evento CDC duplicado sem efeito; delete/tombstone remove ou marca; posição antes do veículo; restart do worker não perde nada; replay completo reconstrói o cache idêntico. | DEL-03 |
| AC-05 | Cada comportamento crítico (lista na Q-13) tem um teste automatizado que foi visto falhar contra um defeito injetado. | DEL-03, FR-05, FR-06, FR-07, FR-08, FR-10, FR-11 |
| AC-06 | O projeto do worker não tem dependência de PostgreSQL nem configuração de conexão com o banco. | C-01 |
| AC-07 | Os projetos dos mock writers não têm dependência de Kafka nem de Valkey. | C-02 |
| AC-08 | C4 Context e Container existem em Mermaid, renderizam no GitHub e contêm apenas elementos que `just e2e` executa. | DEL-01, NFR-07 |
| AC-09 | A SPEC contém todos os itens listados no DEL-02. | DEL-02 |
| AC-10 | Cada decisão da §10 marcada "case §3.5" tem um ADR aceito com alternativas e trade-offs. | DEL-05 |
| AC-11 | `dotnet build` não gera warnings e `dotnet test` passa. | NFR-06 |
| AC-12 | O PR está aberto de `solution` para `main`, sem merge, e o README informa os pré-requisitos, `just up` e `just e2e`. | DEL-07, DEL-08 |
| AC-13 | Todo ADR lista as alternativas, o trade-off aceito e os limites conhecidos da decisão. | NFR-10 |
| AC-14 | Tudo o que foi cortado do escopo está listado na SPEC com o motivo e o que seria feito com mais tempo. | C-08 |
| AC-15 | Um teste aplica o mesmo conjunto de eventos ao caminho de escrita real (incluindo a condição no Valkey, se ela morar no servidor) em várias permutações, com repetições, e sempre obtém a mesma view. | NFR-01, FR-05, FR-06 |
| AC-16 | Um teste derruba o worker por falha injetada em dois pontos (depois de ler o evento e antes de escrevê-lo no Valkey; depois da escrita no Valkey e antes de armazenar o offset), reinicia-o, e a view final é igual à esperada. A falha injetada encerra pelo caminho de erro, com `Close()`; o teste não simula um SIGKILL. O teste é visto falhar contra o defeito injetado "offset confirmado antes do efeito" (ou auto-commit ligado). | NFR-04, FR-10 |
| AC-17 | Reconsumir a partir do offset 0 **sem** esvaziar o cache deixa o cache inalterado. | FR-06 |
| AC-18 | Executar um writer duas vezes com a mesma seed ou o mesmo arquivo de sequência produz a mesma sequência de operações no banco. | FR-13, FR-16 |
| AC-19 | Os writers podem ser configurados para emitir `recordedAt` fora de ordem, inserts de posição duplicados, updates de veículo fora de ordem e deletes, e `just e2e` usa os quatro. | FR-14, FR-15, FR-16 |
| AC-20 | A taxa do writer de posições é um valor de configuração; alterá-lo altera a taxa de inserts. | FR-12 |
| AC-21 | O connector Debezium captura exatamente `vehicles` e `positions`, em uma instância PostgreSQL com `wal_level=logical`. | FR-17 |
| AC-22 | Testes aplicam, pelo caminho de escrita real (incluindo a condição no Valkey, se ela morar no servidor), (a) um `op=r` mais antigo depois de um evento de streaming mais novo do mesmo veículo (HC-07) e (b) a sequência do HC-07b; nos dois casos a view termina com o valor mais novo. | FR-09 |
| AC-23 | Um teste aplica: delete de `v1`; reinserção de `v1` posterior ao delete; um update de `v1` mais velho que o delete. A view termina com o `v1` reinserido (HC-12). | FR-07 |
| AC-24 | A SPEC contém uma tabela requisito → ADR → cenário (`TB-nn`) → teste sem célula vazia para os FR e os comportamentos críticos (Q-13). | NFR-07 |

## 8. Casos difíceis

As sequências são por veículo `v1`. "Mais novo" fica deliberadamente indefinido aqui: é decidido no D-01 e no D-02. As afirmações sobre o Debezium vêm da documentação do connector PostgreSQL e precisam ser confirmadas com eventos capturados (R-07).

| ID | Sequência (ordem de chegada no worker) | O que precisa valer | Comportamento |
|---|---|---|---|
| HC-01 | Posição A (`recordedAt` 10:00:05), depois posição B (`recordedAt` 10:00:01) | o cache mantém A | posição antiga ignorada |
| HC-02 | O writer atualiza `v1` para `IDLE` e depois injeta um update "fora de ordem" para um `ACTIVE` mais antigo | depende do D-01: pela ordem do log, a linha no banco agora é `ACTIVE`; pelo tempo de negócio, o cache mantém `IDLE`; se o banco recusa o update antigo, a linha continua `IDLE` e nenhum evento é gerado | estado antigo ignorado |
| HC-03a | O mesmo registro Kafka entregue duas vezes (restart do worker antes do commit do offset) | a segunda entrega não muda nada | duplicata sem efeito |
| HC-03b | A mesma mudança reemitida pelo Debezium após um restart do connector: um registro Kafka **novo** (offset novo) com o mesmo LSN | a reemissão não muda nada; deduplicação por offset não a pegaria | duplicata sem efeito |
| HC-04 | O writer de posições insere o mesmo `(v1, lat, lng, recordedAt)` duas vezes | o banco aceita o segundo insert (o schema não pode impedi-lo, Q-03): são duas linhas e dois LSNs. Os campos visíveis ao leitor ficam iguais aos de um único insert; campos de versão armazenados podem diferir (D-02) | insert duplicado |
| HC-05 | Uma posição de `v1` chega; o insert de `v1` em `vehicles` chega depois | o case pede para decidir o que o cache mostra nesse intervalo e defender a escolha (D-07). Qualquer que seja a escolha, o cache final não pode depender de qual tópico chegou primeiro (NFR-01) | posição antes do veículo |
| HC-06 | `v1` deletado (evento de delete + tombstone), depois chega uma posição de `v1`. A posição pode ter LSN menor que o delete (lag entre tópicos) ou ter sido inserida depois do delete (sem FK, Q-14) | `v1` não é ressuscitado por um evento mais antigo que o delete; a posição mais nova que o delete segue a mesma regra de posição sem veículo (D-07, Q-14) | delete/tombstone |
| HC-07 | Eventos `op=r` chegando depois de eventos de streaming de `v1`. Um restart durante o snapshot inicial (`snapshot.mode=initial`) refaz o snapshot antes do streaming, então não causa isso. Acontece com um re-snapshot (offsets do connector perdidos, `snapshot.mode=always` ou `when_needed`) ou um snapshot incremental/ad-hoc, cujos chunks se intercalam com o streaming | uma leitura de snapshot nunca regride um estado mais novo. No PostgreSQL, todo `op=r` do snapshot inicial carrega o LSN do ponto de snapshot (a confirmar, R-07) | snapshot→stream |
| HC-07b | Uma transação T1 altera `v1` antes do ponto de snapshot e faz commit depois dele. O snapshot lê o valor anterior (`op=r`, LSN do ponto de snapshot); o streaming entrega a mudança de T1 com o seu LSN original, **menor** que o do `op=r` | o cache termina com o valor de T1: a mudança não pode ser descartada como mais velha que o `op=r`. Acontece já no snapshot inicial; a confirmar com evento capturado (R-07) | snapshot→stream |
| HC-08 | Worker morto depois de escrever no Valkey e antes do commit do offset | os eventos são reprocessados e o cache não muda | restart |
| HC-09 | Cache reconstruído a partir do offset 0 | cache idêntico ao anterior | replay |
| HC-10 | O tópico de `vehicles` é compactado e o tombstone de um `v1` deletado expirou (`delete.retention.ms`), enquanto `positions` mantém todos os registros. O replay a partir do 0 encontra posições de um veículo que já não existe no tópico | o cache reconstruído precisa ser igual ao original (D-09, D-23) | replay vs retenção |
| HC-11 | O Valkey reinicia sem persistência depois de o worker ter confirmado os offsets | a view fica vazia e o worker não reprocessa; a recuperação precisa ser definida (D-09, D-23) | autorreparo |
| HC-12 | `v1` deletado (evento de delete + tombstone); depois `v1` é inserido de novo (posterior ao delete, no domínio de ordenação do D-06); depois chega um update de `v1` mais velho que o delete | o insert novo recria `v1`; o update mais velho que o delete continua ignorado (Q-06, D-06) | reinserção |

## 9. Ambiguidades do case — interpretações adotadas

| ID | Ambiguidade | Interpretação adotada | Por quê |
|---|---|---|---|
| Q-01 | Dentro de uma partição do Kafka, os eventos chegam na ordem do log. O que é, então, um "update fora de ordem" de um veículo? | O writer carimba cada update com um tempo de negócio (ou versão); um update fora de ordem chega ao banco com um carimbo mais antigo que o último da linha. Consequência para o D-10: `vehicles` tem uma coluna de carimbo de negócio. Se o cache segue esse carimbo, a ordem do log ou se o banco recusa o update antigo é o D-01. | Sem um carimbo, "fora de ordem" não tem significado dentro de uma partição, e o writer não consegue provocar um update fora de ordem (§2.1 ficaria impossível de cumprir). |
| Q-02 | "Posição mais recente": mais recente por `recordedAt` ou por chegada? | Mais recente por `recordedAt`, com um desempate determinístico obrigatório (ex.: posições com o mesmo `recordedAt`); qual desempate usar é o D-02. | O case §1 chama um `recordedAt` mais antigo de "antigo" e o §2.1 injeta `recordedAt` fora de ordem. |
| Q-03 | "Insert duplicado" de posição: uma segunda linha ou a mesma mudança reentregue? | Dois tipos, os dois sem efeito nos campos visíveis ao leitor (estado, `lat`, `lng`, `recordedAt`; campos internos de versão podem mudar): **A** mudança reentregue, mesmo LSN (HC-03a, HC-03b); **B** insert duplicado do writer, duas linhas e dois LSNs (HC-04). Testados separadamente. O schema (D-10) não pode impedir o writer de produzir o tipo B. | O §2.1 pede duplicatas ao writer; o §1 pede idempotência sob reentrega. |
| Q-04 | `DECOMMISSIONED` versus delete da linha. | `DECOMMISSIONED` é um update de estado comum (veículo continua visível, com posição); só o delete da linha (`op=d` / tombstone) é um delete. O worker não dá significado especial a nenhum valor de estado. | O case §1 põe "a decommissioned or deleted vehicle" no mesmo item (Deletes / tombstones). A interpretação os separa porque só o delete gera `op=d`/tombstone e o worker não dá significado a valores de estado (Q-05). Risco registrado no R-08. |
| Q-05 | O worker precisa impor `REGISTERED → ACTIVE → …`? | Não. O worker projeta o que a origem registrou: o estado é um texto vindo da origem, sem lista fixa de valores nem validação de transição no código. A ordem entre updates continua sendo decidida pelo carimbo (Q-01, D-01). | A lista é um exemplo (`e.g.`); impô-la seria inventar uma regra. |
| Q-06 | Um `vehicleId` deletado pode ser inserido de novo? | Sim. Um insert mais novo que o delete recria o veículo; um evento mais velho que o delete continua ignorado. O delete é tratado como um evento com versão (forma no D-06). Coberto por teste (AC-23); inclusão no `just e2e` fica para a SPEC. | O tratamento do tombstone muda conforme a resposta. |
| Q-07 | O que acontece com as posições de um veículo deletado (FK com cascade ou não)? | `positions` sem FK para `vehicles`: as posições permanecem no banco, o tópico de posições só tem inserts e o delete de veículo não gera eventos de posição. O worker ignora posições mais velhas que o delete (D-06). | Cascade geraria rajadas de delete de posição, semântica que o case não menciona; FK sem cascade impediria o FR-15; a FK não evitaria a corrida no Kafka (HC-05). |
| Q-08 | O que é o "leitor do cache" do diagrama Context? | Um ator externo (UI de rastreamento, alertas, regras de risco); no `just e2e`, a etapa de asserção lê o Valkey como um leitor leria e faz esse papel. Nenhum serviço novo. Formato da asserção no D-18. | O C4 precisa do ator; acrescentar um serviço não foi pedido. |
| Q-09 | "Cache idêntico" significa byte a byte? | Não byte a byte: o mesmo conjunto de chaves, cada uma com os mesmos campos e valores, **incluindo** versões internas e marcas de delete (diferente da Q-03, que olha só os campos visíveis). O cache, portanto, não guarda nada derivado do tempo de processamento (`processedAt`, contadores, TTL pelo relógio). Comparação por exportação ordenada via `SCAN` (D-09, D-18). | Necessário para tornar o AC-03 testável. |
| Q-10 | Um único documento de ADR ou vários? | Cinco ADRs agrupados por tema; o entregável "ADR" do case é o conjunto. Decisões que o case não pede em ADR ficam na SPEC. | O case §3.5 pede o registro das decisões, não um documento para cada uma. |
| Q-11 | É preciso suportar várias réplicas do worker? | Implantação com 1 réplica; a correção precisa valer em restart e em rebalance do consumer group. Escalar horizontalmente fica fora do escopo, mas o design não pode impedir. Consequência no D-03: comparar-e-escrever no cliente deixa de ser seguro durante o rebalance. | Só o restart é exigido (case §3.3); o rebalance decorre do restart. |
| Q-12 | O leitor precisa obter as duas respostas em uma única operação? | Não é exigido: o case §2.3 é ilustrativo. O requisito é um round trip (um comando, `MGET` ou pipeline), sem cálculo na leitura (NFR-05). Com chaves separadas, o D-05 precisa declarar que a leitura deixa de ser atômica entre estado e posição. | Mantém "chaves separadas" em aberto no D-05. |
| Q-13 | Quais comportamentos são "críticos" e precisam ser automatizados? | Críticos, com teste automatizado dedicado e visto falhar contra defeito injetado: posição/estado antigo ignorado, duplicata sem efeito (tipos A e B), delete/tombstone, posição antes do veículo, restart sem perda, replay idêntico. "Atualização de estado refletida" e "nova posição refletida" são cobertos pelos mesmos testes e pelo `just e2e`. O nível de cada teste fica na SPEC. | O case §3.3 diz "automate the critical ones" sem listá-los; a barra mínima do §4 cita duplicatas, desordem e replay. |
| Q-14 | Pode ser inserida uma posição para um veículo já deletado (sem FK)? | Sim, é possível (Q-07, sem FK). Posição de veículo deletado (mais nova que o delete), ainda não visto ou inexistente recebe o mesmo tratamento: a regra do D-07. Posição mais velha que o delete continua ignorada. | O worker não distingue pelo CDC "ainda vai chegar" de "nunca vai chegar"; uma regra em vez de três. |

## 10. Registro de decisões

Cada linha é registrada num ADR por tema (ADR-0001 a 0005) ou na SPEC (Q-10). "Case §3.5" marca os temas que o case exige explicitamente no ADR. As notas registram fatos e incompatibilidades conhecidos antes de decidir, não a decisão.

| ID | Decisão | Opções a comparar | Notas | Case §3.5 | Depende de |
|---|---|---|---|---|---|
| D-01 | O que "mais novo" significa para o estado do veículo | `source.lsn` · `source.ts_ms` (tempo de commit na origem) · coluna de tempo de negócio/versão · combinações · o banco recusa o update com carimbo antigo (`UPDATE … WHERE carimbo < :novo`) | O `ts_ms` do envelope é tempo de processamento e muda na reemissão. O LSN do PostgreSQL é global ao WAL, portanto comparável entre os dois tópicos, mas o LSN de uma mudança não é a ordem de commit entre transações; para a mesma linha, os locks de linha o tornam monotônico entre escritas, mas não entre uma leitura de snapshot (`op=r`) e uma escrita: uma transação aberta durante o snapshot e confirmada depois dele chega pelo streaming com LSN menor que o do `op=r` (HC-07b, a confirmar com evento capturado, R-07). O LSN de commit (`source.sequence`, `txId`) e o carimbo de negócio não têm esse problema. Incompatibilidade conhecida: cache pelo carimbo de negócio + banco aceitando o update antigo + tópico de `vehicles` compactado não reconstrói um cache idêntico, porque a compactação guarda o último registro **por offset**, que é o update antigo (Q-09, AC-03). | sim | D-10 |
| D-02 | Desempate de posições com o mesmo `recordedAt` | `source.lsn` · id da posição · `source.sequence` | O critério principal já é `recordedAt` (Q-02). Valem as notas sobre LSN do D-01. | sim | D-10 |
| D-03 | Mecanismo de escrita condicional no Valkey | script ou function no servidor · `WATCH`/`MULTI` · comparar e escrever no cliente | Comparar e escrever no cliente não é seguro: durante um rebalance, dois consumidores podem escrever a mesma chave (Q-11), e com dois tópicos a mesma chave pode ter mais de um escritor (D-19). | sim | D-05, D-19 |
| D-04 | Mecanismo de idempotência | apenas escritas protegidas por versão · armazenamento de dedup por LSN · dedup por offset Kafka · combinações | Dedup por offset não pega o HC-03b. Qualquer armazenamento de dedup com expiração quebra o replay. | sim | D-01, D-02 |
| D-05 | Schema de chave/valor do Valkey | um hash por veículo · chaves separadas para estado e posição · versões armazenadas por grupo de campos | Precisa atender à NFR-05 (um round trip). Com chaves separadas, a leitura não é atômica entre estado e posição, e isso precisa ser declarado (Q-12). | sim | D-01, D-02 |
| D-06 | Semântica de delete e tombstone | remover a chave · marcar com versão (tombstone lógico) · marcar com expiração; regras de ressurreição e de reinserção | Remover a chave perde a versão e permite ressurreição (HC-06). A expiração depende do relógio local e conflita com a NFR-01 e a Q-09. Reinserção permitida: um insert mais novo que o delete recria o veículo (Q-06, HC-12). "Mais velho que o delete" (Q-07, Q-14, HC-06, HC-12) exige um domínio de ordenação comum entre o delete e as posições, ou uma regra explícita de conversão: posições são ordenadas por `recordedAt` (Q-02), o estado pelo D-01. Um `DELETE` não grava colunas: o `op=d` não tem carimbo de negócio próprio, e o seu `before` depende de `REPLICA IDENTITY` (só a PK com `DEFAULT`, a linha inteira com `FULL`). | sim | D-01, D-02, D-05, D-10, D-12 |
| D-07 | Posição antes do veículo | gravar uma entrada parcial · guardar a posição em uma estrutura pendente · descartá-la | Descartar faz o resultado depender da intercalação dos tópicos (viola a NFR-01). Guardar em memória e confirmar o offset perde a posição no restart (NFR-04). A mesma regra cobre veículo ainda não visto, inexistente ou deletado antes da posição (Q-14). | sim | D-05, D-06 |
| D-08 | Semântica de snapshot→stream | `snapshot.mode`; tratar `op=r` como insert no seu LSN · ignorar `op=r` mais antigo que a versão armazenada | Ver HC-07 e HC-07b: tratar `op=r` no LSN do snapshot é incompatível com ordenar pelo LSN de mudança (D-01). | sim | D-01 |
| D-09 | Semântica de replay | gatilho (reset de offset vs consumer group novo); esvaziar o cache ou não; retenção e compactação dos tópicos; recuperação após perda do cache | Ver HC-10, HC-11 e a incompatibilidade registrada no D-01. A igualdade já está fixada pela Q-09 (exportação ordenada via `SCAN`). | sim | D-05, D-23 |
| D-10 | Schema da origem | PKs, colunas de versão/tempo, `REPLICA IDENTITY`, tipos das colunas | Restrições já confirmadas: `vehicles` tem coluna de carimbo de negócio (Q-01); a chave de `positions` aceita insert duplicado (Q-03, HC-04); reinserção de `vehicleId` permitida (Q-06); sem FK de `positions` para `vehicles` (Q-07, Q-14); estado em texto livre (Q-05). | sim (PostgreSQL) | — |
| D-11 | Chaves e partições dos tópicos | chave padrão (PK da tabela) · `message.key.columns` = id do veículo para posições · número de partições | Com a chave padrão, as posições de um veículo se espalham entre partições, a não ser que a PK seja o id do veículo. | sim (Kafka) | D-10 |
| D-12 | Configuração do Debezium e do Kafka Connect | JSON com ou sem schema · Avro/JSON Schema com schema registry · SMT de unwrap vs envelope bruto · `tombstones.on.delete` · heartbeat · metadados de transação | A SMT de unwrap pode descartar os metadados de origem necessários ao D-01/D-02, se não for configurada para mantê-los. Na configuração padrão ela também pode descartar o `op=d` e o tombstone (`delete.handling.mode`/`drop.tombstones`, ou `delete.tombstone.handling.mode` nas versões novas), apagando a versão do delete que a Q-06 exige; confirmar na versão escolhida. | sim (Debezium) | D-06, D-08 |
| D-13 | Cliente Kafka .NET | `Confluent.Kafka` · alternativas encontradas na avaliação | — | sim | D-20 |
| D-14 | Cliente Valkey .NET | `StackExchange.Redis` · Valkey GLIDE | — | sim | D-03 |
| D-15 | Deploy do Kafka e do Connect no Kubernetes | operador (ex.: Strimzi) · manifests simples; KRaft; imagens com versão fixa | — | sim (Kafka) | D-17 |
| D-16 | Deploy e configuração do PostgreSQL | imagem/versão, `wal_level`, slots, script de inicialização | — | sim (PostgreSQL) | D-10 |
| D-17 | Provisionamento do cluster e papel das ferramentas | `just up` cria um cluster (kind/k3d) · exige um existente; o que cabe ao `devenv` e ao `devspace` | Maior risco de reprodutibilidade (R-01). | não | — |
| D-18 | Verificação ponta a ponta | como derivar a view esperada (ex.: da sequência determinística dos writers); formato da asserção | O leitor é a etapa de asserção do e2e e a CLI é só recuo (Q-08). A fechar aqui: o e2e precisa fazer o worker receber de fato um estado velho (com "o banco recusa" ou "ordem do log" no D-01, isso não acontece) e duplicatas do tipo A, não só do tipo B (Q-03). | não | D-05, D-09 |
| D-19 | Topologia do worker | um processo com um consumidor por tópico · um consumidor para os dois; sequenciamento por partição | Uma réplica, correta em restart e rebalance (Q-11, NFR-11). | não | D-13 |
| D-20 | Commit de offset e política de erro | gravar o offset depois da escrita no Valkey; evento venenoso: parar e alertar · tópico de dead-letter · pular | Pular ou mandar para dead-letter deixa um buraco que o replay reproduz. Ligado ao invariante "offset só depois do efeito" (FR-10, NFR-04, AC-16). | não | D-04 |
| D-21 | Formato dos mock writers | uma app com dois modos · duas apps; linguagem; biblioteca de acesso a dados (.NET); formato do arquivo de sequência | A biblioteca de acesso a dados é uma escolha de biblioteca .NET. | sim (biblioteca) | D-10 |
| D-22 | Observabilidade e health | logs estruturados; lag do consumidor; probe de health ou nenhum | — | não | D-19 |
| D-23 | Servidor Valkey | versão, persistência (nenhuma · RDB · AOF), política de eviction, deploy | A persistência troca custo pelo HC-11; o eviction não pode remover versões nem marcas de delete. | sim (Valkey) | D-09 |

**Ordem proposta:** D-10 → D-01/D-02 → D-05 → D-03/D-04 → D-06/D-07/D-08 → D-11/D-12 → D-09/D-23 → D-17 → o restante. Na prática, o D-17 é antecipado porque o ambiente é o maior risco de reprodutibilidade.

## 11. Riscos

| ID | Risco | Probabilidade / impacto | Mitigação |
|---|---|---|---|
| R-01 | O ambiente (`devenv` + `devspace` + Kubernetes + Debezium) não roda na máquina de quem executa | média / alto | decidir o D-17 cedo; provar o `just e2e` em um clone limpo dentro do Linux; manter a stack mínima |
| R-03 | A interpretação de "update fora de ordem" (Q-01) difere da pretendida pelo case | média / alto | tornar o D-01 explícito, mostrar as opções e os limites de cada uma |
| R-04 | O replay não fica idêntico por causa de retenção, compactação, perda do cache ou campos de tempo de processamento | média / alto | D-09, D-23, Q-09, HC-10, HC-11 |
| R-05 | Kafka, Connect, Postgres e Valkey excedem os recursos de um notebook | baixa / médio | um único broker; os manifests não definem requests nem limits |
| R-07 | Detalhes do Debezium presumidos em vez de observados (formato do evento, chaves, tipos, comportamento do snapshot) | média / médio | capturar eventos reais como fixtures antes de escrever o parser |
| R-08 | Leitura alternativa do case: `DECOMMISSIONED` removeria ou marcaria o veículo (o §1 cita "decommissioned or deleted" no item de deletes) | média / médio | decisão explícita na Q-04, defendida no ADR do D-06; mudar exigiria uma regra de projeção por valor de estado |
