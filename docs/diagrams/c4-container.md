# C4 — Containers

Tudo roda no namespace `fleetcore` do cluster kind criado pelo `just up` (SPEC-0001). Uma réplica de cada. As setas seguem o sentido dos dados.

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 340}}}%%
flowchart TB
  subgraph k8s["Cluster kind, namespace fleetcore"]
    writers["<b>Mock writers</b><br/>[Container: .NET 10, um Job por fase]<br/>Um executável para veículos e posições<br/>No e2e, modo replay (JSONL)"]:::container
    pg[("<b>PostgreSQL</b><br/>[Container: PostgreSQL 17, StatefulSet]<br/>Tabelas vehicles e positions<br/>wal_level=logical")]:::container
    connect["<b>Kafka Connect + Debezium</b><br/>[Container: Deployment]<br/>Connector fleet: pgoutput,<br/>publicação filtrada, snapshot inicial"]:::container
    kafka[("<b>Kafka</b><br/>[Container: StatefulSet KRaft, um nó]<br/>fleet.public.vehicles e fleet.public.positions<br/>3 partições, retenção infinita")]:::container
    worker["<b>Worker</b><br/>[Container: .NET 10 Worker Service]<br/>Um consumidor nos dois tópicos"]:::container
    valkey[("<b>Valkey</b><br/>[Container: Valkey 8.1, StatefulSet]<br/>AOF appendfsync always<br/>Um hash vehicle:{id} por veículo")]:::container
  end
  reader(["<b>Leitor do cache</b><br/>[Pessoa]<br/>No e2e, o export-cache.sh"]):::person

  writers -->|"INSERT, UPDATE, DELETE (SQL)"| pg
  pg -->|"slot de replicação lógica"| connect
  connect -->|"eventos de mudança (JSON sem schema)"| kafka
  kafka -->|"consumo; offset armazenado depois da escrita"| worker
  worker -->|"apply_state, apply_delete, apply_position (Lua)"| valkey
  valkey -->|"SCAN, HGETALL"| reader

  classDef person fill:#08427b,stroke:#052e56,color:#fff
  classDef container fill:#1168bd,stroke:#0b4884,color:#fff
  style k8s fill:none,stroke:#888,stroke-dasharray:5 5
```

Fora do diagrama: o `just e2e` também opera o ambiente. Ele registra o connector, lê os offsets do grupo e, no replay, para o worker, reposiciona os offsets e apaga `vehicle:*` (ADR-0003).
