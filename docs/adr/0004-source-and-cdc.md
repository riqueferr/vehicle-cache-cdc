# ADR-0004: origem e CDC — PostgreSQL, Debezium e Kafka

| Status | Aceito |
|---|---|
| Data | 2026-12-07 |
| Decisor | Henrique |
| Origem | RFC-0001 (D-10, D-11, D-12, D-15, D-16), case §2.1, §6 |

## Contexto

O worker só conhece o que o Debezium emite: tudo o que a ordenação usa precisa estar na linha. O writer precisa gravar inserts duplicados de posição, um `vehicle_id` deletado pode voltar, e nenhum segredo pode ir para o repositório.

## Decisão

### Schema de origem

```sql
CREATE TABLE vehicles (
    vehicle_id text        PRIMARY KEY CHECK (vehicle_id <> ''),
    state      text        NOT NULL,
    updated_at timestamptz NOT NULL   -- business timestamp supplied by the writer; no DEFAULT
        CHECK (updated_at >= '0001-01-01 00:00:00+00' AND updated_at < '10000-01-01 00:00:00+00')
);
ALTER TABLE vehicles REPLICA IDENTITY FULL;

CREATE TABLE positions (
    position_id bigint           GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    vehicle_id  text             NOT NULL CHECK (vehicle_id <> ''),   -- no FK to vehicles
    lat         double precision NOT NULL CHECK (lat BETWEEN -90 AND 90),
    lng         double precision NOT NULL CHECK (lng BETWEEN -180 AND 180),
    recorded_at timestamptz      NOT NULL
        CHECK (recorded_at >= '0001-01-01 00:00:00+00' AND recorded_at < '10000-01-01 00:00:00+00')
);
```

`positions` é uma tabela só de insert, e o worker não depende de o produtor respeitar isso: um `u` ou `d` nela é ignorado, com aviso no log, e o offset avança. O `writer` também não tem permissão para fazê-los.

### PostgreSQL

Imagem oficial com tag fixa, uma réplica, `-c wal_level=logical`, DDL no `docker-entrypoint-initdb.d`. Dois papéis: `debezium` (`REPLICATION`, dono das tabelas, `CREATE` no banco) e `writer` (DML em `vehicles`; só `SELECT` e `INSERT` em `positions`). Senhas geradas pelo `just up` num Secret.

### Debezium e Connect

| Tema | Configuração |
|---|---|
| captura | `pgoutput`, só `public.vehicles` e `public.positions`, publicação `filtered` |
| tópicos | `fleet.public.vehicles` e `fleet.public.positions`, criados pelo connector |
| formato | `JsonConverter` sem schema; sem schema registry |
| envelope | bruto, sem SMT |
| tombstones | `tombstones.on.delete=true` (o padrão), ignorados pelo worker ([ADR-0002](0002-view-model-delete-and-race.md)) |
| snapshot e retenção | [ADR-0003](0003-snapshot-replay-offsets-durability.md) |
| senha | `${env:…}` pelo `EnvVarConfigProvider`; nada no JSON versionado |

O connector é registrado por `PUT /connectors/fleet/config` numa receita `just`, nunca pelo deploy: o e2e precisa gravar linhas antes para exercitar o snapshot. A imagem `quay.io/debezium/connect` já traz o plugin.

### Kafka

Um nó KRaft em StatefulSet com PVC, imagem `apache/kafka`. **Chaves padrão** (PK de cada tabela), **3 partições** por tópico, replication factor 1.

## Raciocínio

- `updated_at` vem do writer, não de `DEFAULT now()`: "fora de ordem" é um carimbo de negócio mais antigo.
- `REPLICA IDENTITY FULL` põe o `updated_at` no `before` do `op=d`, que é a versão do delete.
- A PK sintética em `positions` permite o insert duplicado e desempata a ordem.
- `double precision` evita a codificação especial que o `numeric` traria no Debezium. 
- Os `CHECK` recusam na origem o que não deve virar evento: coordenada fora de faixa, `vehicle_id` vazio e carimbo fora dos anos 0001 a 9999 (inclui `infinity`), que o parser não converte. Uma linha que o worker não consegue ler para o cache inteiro e fica no log para o replay.
- `u` e `d` em `positions` são ignorados em vez de tratados como erro: um expurgo de posições antigas é uma operação plausível, e não pode parar o worker nem impedir o replay do offset 0.
- Com a chave `position_id`, as posições de um veículo se espalham pelas partições e chegam fora de ordem de verdade. A projeção não depende de ordem, então o ambiente a exercita.
- O envelope bruto já traz `op` e `before`; sem SMT, nada pode descartar o delete.
- Tombstones ligados porque o case pede para tratá-los (§2.2): o `just e2e` passa por tombstones reais, e o tópico segue pronto para compactação.
- Um broker só não justifica operador.

## Alternativas consideradas

| Alternativa | Por que não |
|---|---|
| `version bigint` no lugar de `updated_at` | não é comparável com o `recorded_at` das posições |
| PK `(vehicle_id, recorded_at)` em `positions` | recusaria o insert duplicado |
| FK de `positions` para `vehicles` | impede o delete, ou gera rajadas de delete em cascata |
| `REPLICA IDENTITY DEFAULT` | o delete chegaria só com a PK |
| `message.key.columns=vehicle_id` | ordem por veículo que a projeção não precisa, e esconderia a desordem |
| 1 partição por tópico | não exercita a atribuição de partições |
| Avro com schema registry | mais um componente para duas tabelas fixas |
| SMT `ExtractNewRecordState` | a configuração padrão pode descartar o `op=d` |
| Strimzi, operador de PostgreSQL, ZooKeeper | peças demais para uma instância de cada |
| um papel único no banco | o writer ganharia replicação sem precisar |
| tratar `u` e `d` de `positions` como erro | um único `DELETE` pararia o worker e o replay até uma intervenção manual |
| só tirar a permissão do `writer` | o dono da tabela e o superusuário continuariam capazes de parar o worker |

## Trade-offs aceitos

- Sem replicação nem alta disponibilidade.
- O worker depende da forma do envelope do Debezium.
- O papel `debezium` tem mais que o mínimo, por exigência da publicação `filtered`.
- `REPLICA IDENTITY FULL` grava a linha inteira no WAL; irrelevante numa tabela pequena.

## Onde esta decisão quebra

- **`UPDATE` ou `DELETE` em `positions` não chegam ao cache:** a posição apagada ou corrigida na origem continua na view até chegar uma mais nova. Uma correção precisa ser um `INSERT`.
- **Carimbos muito distantes:** acima do ano 2255, os microssegundos passam de 2^53 e a comparação em Lua deixa de ser exata ([ADR-0001](0001-ordering-and-idempotency.md)). O `CHECK` não restringe isso.
- Mudança de schema na origem não é negociada: o parser precisa acompanhar.
- Um slot sem consumidor retém WAL; sem heartbeat, tráfego fora das tabelas capturadas também.
- A perda do volume do Kafka perde tópicos e offsets.

## Verificação

- Eventos reais capturados como fixtures antes do parser: envelope, `before` completo no `op=d`, formato do `timestamptz`.
- Conferido no spike do ambiente, não pelo `just e2e` (corte registrado no README): `wal_level`, as duas tabelas capturadas, 3 partições, `cleanup.policy=delete`, `retention.ms=-1`.
- `just up`: connector `RUNNING`, autenticado com a senha do Secret.
