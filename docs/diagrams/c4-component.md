# C4 — Componentes do worker

Um processo, um consumidor inscrito nos dois tópicos, uma mensagem por vez (SPEC-0001). Não há merge entre tópicos: cada evento é aplicado sozinho por um script que compara versões dentro do Valkey (ADR-0001).

```mermaid
C4Component
  title Componentes — NsTech.VehicleCache.Worker
  ContainerQueue(kafka, "Kafka", "fleet.public.vehicles, fleet.public.positions")
  ContainerDb(valkey, "Valkey", "vehicle:<id>")
  Container_Boundary(worker, "Worker") {
    Component(loop, "ProjectionWorker", "BackgroundService", "Laço Consume → Parse → Apply → StoreOffset; erro de processamento encerra com código 1 (ADR-0003)")
    Component(parser, "CdcEventParser", "classe estática", "Envelope Debezium → CacheCommand; carimbos em µs; lat/lng como texto do JSON")
    Component(writer, "ValkeyCacheWriter", "ICacheWriter", "Um script Lua por tipo de comando, com a chave vehicle:<id>")
    Component(scripts, "Scripts Lua", "apply_state, apply_delete, apply_position", "Escrita condicional à versão: updated_at, deleted_at, recorded_at e position_id")
  }
  Rel(loop, kafka, "Consume, StoreOffset", "Confluent.Kafka")
  Rel(loop, parser, "Parse(topic, value)")
  Rel(loop, writer, "ApplyAsync(command)")
  Rel(writer, scripts, "carrega os recursos embutidos")
  Rel(writer, valkey, "ScriptEvaluateAsync", "StackExchange.Redis")
```
