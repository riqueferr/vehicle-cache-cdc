# C4 — Contexto

O cache de veículos visto de fora: quem grava, quem lê e o que fica no meio (DEL-01). Corresponde ao que o `just e2e` executa. O PostgreSQL é o banco operacional do sistema de frota, fora do sistema de cache: o cache só o enxerga pelo WAL.

As setas seguem o sentido dos dados; o rótulo diz como se lê ou grava. Cinza é externo ao sistema.

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 340}}}%%
flowchart TB
  writers["<b>Mock writers</b><br/>[Sistema externo]<br/>Fazem o papel do sistema de frota"]:::external
  pg[("<b>PostgreSQL</b><br/>[Sistema externo]<br/>Tabelas vehicles e positions<br/>wal_level=logical")]:::external
  subgraph cache["NsTech.VehicleCache [Sistema]&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;"]
    cdc["<b>Debezium + Kafka</b><br/>Tópicos fleet.public.vehicles<br/>e fleet.public.positions"]:::system
    worker["<b>Worker .NET 10</b><br/>Projeta os eventos no Valkey<br/>Nunca consulta o PostgreSQL"]:::system
    valkey[("<b>Valkey</b><br/>Um hash vehicle:{id} com o estado<br/>atual e a posição mais recente")]:::system
  end
  reader(["<b>Leitor do cache</b><br/>[Pessoa]<br/>No e2e, o export-cache.sh"]):::person

  writers -->|"insert, update, delete (SQL)"| pg
  pg -->|"WAL, lido pelo Debezium (pgoutput)"| cdc
  cdc -->|"eventos, consumidos pelo worker"| worker
  worker -->|"escrita condicional (script Lua)"| valkey
  valkey -->|"HGETALL vehicle:{id}"| reader

  classDef person fill:#08427b,stroke:#052e56,color:#fff
  classDef system fill:#1168bd,stroke:#0b4884,color:#fff
  classDef external fill:#6b6b6b,stroke:#4d4d4d,color:#fff
  style cache fill:none,stroke:#888,stroke-dasharray:5 5
```
