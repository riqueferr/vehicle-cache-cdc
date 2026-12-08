# C4 — Containers

Tudo roda no namespace `fleetcore` do cluster kind criado pelo `just up` (SPEC-0001). Uma réplica de cada.

```mermaid
C4Container
  title Containers — namespace fleetcore
  Person(reader, "Leitor do cache", "export-cache.sh no e2e")
  System_Boundary(k8s, "Cluster kind fleetcore") {
    Container(writers, "Mock writers", ".NET 10, Job por fase", "Modo replay (um arquivo JSONL por fase); escrevem só no PostgreSQL")
    ContainerDb(pg, "PostgreSQL 17", "StatefulSet, wal_level=logical", "Tabelas vehicles e positions")
    Container(connect, "Kafka Connect + Debezium", "Deployment", "Connector fleet: pgoutput, publicação filtrada, snapshot inicial")
    ContainerQueue(kafka, "Kafka", "StatefulSet KRaft, um nó", "fleet.public.vehicles e fleet.public.positions, 3 partições, retenção infinita")
    Container(worker, "Worker", ".NET 10 Worker Service", "Um consumidor nos dois tópicos; escrita condicional por script Lua")
    ContainerDb(valkey, "Valkey 8.1", "StatefulSet, AOF appendfsync always", "Um hash vehicle:<id> por veículo")
  }
  Rel(writers, pg, "INSERT, UPDATE condicional, DELETE", "SQL")
  Rel(connect, pg, "slot de replicação lógica", "pgoutput")
  Rel(connect, kafka, "eventos de mudança (JSON, sem schema)", "Kafka")
  Rel(worker, kafka, "consome; offset armazenado depois da escrita", "Kafka")
  Rel(worker, valkey, "script Lua apply_state / apply_delete / apply_position", "RESP")
  Rel(reader, valkey, "SCAN, HGETALL", "RESP")
```
