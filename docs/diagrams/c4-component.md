# C4 — Componentes do worker

Um processo, um consumidor inscrito nos dois tópicos, uma mensagem por vez (SPEC-0001). Não há merge entre tópicos: cada evento é aplicado sozinho por um script que compara versões dentro do Valkey (ADR-0001). Os números das setas são a ordem de cada mensagem.

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 340}}}%%
flowchart TB
  kafka[("<b>Kafka</b><br/>[Container]<br/>fleet.public.vehicles<br/>fleet.public.positions")]:::container
  subgraph w["Worker [Container]"]
    loop["<b>ProjectionWorker</b><br/>[BackgroundService]<br/>Em erro de processamento, encerra<br/>com código 1 sem armazenar o offset"]:::component
    parser["<b>CdcEventParser</b><br/>[classe estática]<br/>Envelope Debezium para CacheCommand<br/>Ignora tombstone e update/delete de posição"]:::component
    writer["<b>ValkeyCacheWriter</b><br/>[ICacheWriter]<br/>Um script por tipo de comando"]:::component
    scripts["<b>Scripts Lua</b><br/>[recursos embutidos, executados no Valkey]<br/>apply_state, apply_delete, apply_position<br/>Ordem e idempotência: só o mais novo grava"]:::component
  end
  valkey[("<b>Valkey</b><br/>[Container]<br/>vehicle:{id}")]:::container

  kafka -->|"1. Consume"| loop
  loop -->|"2. Parse(topic, value)"| parser
  loop -->|"3. ApplyAsync(command)"| writer
  loop -->|"4. StoreOffset, depois da escrita"| kafka
  writer -->|"carrega o texto"| scripts
  writer -->|"ScriptEvaluateAsync"| valkey

  classDef container fill:#1168bd,stroke:#0b4884,color:#fff
  classDef component fill:#85bbf0,stroke:#5d82a8,color:#000
  style w fill:none,stroke:#888,stroke-dasharray:5 5
```
