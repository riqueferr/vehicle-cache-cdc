# C4 — Contexto

O cache de veículos visto de fora: quem grava, quem lê e o que fica no meio (DEL-01). Corresponde ao que o `just e2e` executa. O PostgreSQL é o banco operacional do sistema de frota, fora do sistema de cache: o cache só o enxerga pelo WAL.

```mermaid
C4Context
  title Contexto — cache de veículos por CDC
  System_Ext(writers, "Mock writers", "Fazem o papel do sistema de frota: inserem, atualizam e apagam veículos, inserem posições")
  SystemDb_Ext(pg, "PostgreSQL", "Banco operacional: tabelas vehicles e positions, wal_level=logical")
  Person(reader, "Leitor do cache", "Pergunta onde o veículo está e em que estado; no e2e, o export-cache.sh")
  System_Boundary(cache, "NsTech.VehicleCache") {
    SystemQueue(cdc, "Debezium + Kafka", "Kafka Connect com o connector Debezium; tópicos fleet.public.vehicles e fleet.public.positions")
    System(worker, "Worker .NET 10", "Projeta os eventos CDC no Valkey; nunca consulta o PostgreSQL")
    SystemDb(valkey, "Valkey", "Um hash vehicle:<id>: estado atual e posição mais recente")
  }
  Rel(writers, pg, "insert, update, delete", "SQL")
  Rel(cdc, pg, "lê o WAL", "slot lógico, pgoutput")
  Rel(worker, cdc, "consome os dois tópicos", "Kafka")
  Rel(worker, valkey, "escrita condicional", "script Lua")
  Rel(reader, valkey, "HGETALL vehicle:<id>", "RESP")
  UpdateRelStyle(writers, pg, $offsetX="-45", $offsetY="-55")
  UpdateRelStyle(worker, cdc, $offsetX="-50", $offsetY="-62")
  UpdateRelStyle(worker, valkey, $offsetX="-40", $offsetY="-62")
```
