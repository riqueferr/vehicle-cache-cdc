# ADR-0003: snapshot, replay, commit de offset, política de erro e durabilidade do Valkey

| Status | Aceito |
|---|---|
| Data | 2026-12-07 |
| Decisor | Henrique |
| Origem | RFC-0001 (D-08, D-09, D-20, D-23), case §1, §2.2, §3.3, §7 |

## Contexto

O replay desde o offset 0 é o oráculo de correção (case §7) e um restart no meio do stream não pode perder nada (§3.3). Isso depende de quatro pontos: como o snapshot entra, o que fica retido no Kafka, quando o offset é confirmado e se o Valkey perde escritas já confirmadas (HC-11).

## Decisão

### Snapshot

`snapshot.mode=initial`, sem snapshot incremental. O `op=r` entra como upsert pelo carimbo da linha ([ADR-0001](0001-ordering-and-idempotency.md)).

### Replay

- **Retenção:** os dois tópicos com `cleanup.policy=delete` e `retention.ms=-1`, sem compactação, que apagaria o `op=d`.
- **Gatilho:** reset dos offsets do mesmo consumer group para o início, com o worker parado e o group `Empty`.
- **Convergência:** a linha sentinela do cenário está no Valkey e o offset do group é o fim do log em todas as partições. Partição com fim 0 é dispensada; partição sem offset confirmado conta como não convergida.
- **Procedimento** (`just replay` e etapa final do `just e2e`):
  1. esperar a convergência, parar o worker e exportar o cache (A);
  2. resetar os offsets sem esvaziar o cache, reconsumir e exportar (B): exigir A = B;
  3. apagar `vehicle:*`, resetar, reconstruir e exportar (C): exigir A = C.

  Depois de cada reset e do apagamento, o script confere que eles aconteceram: sem isso, as etapas 2 e 3 passariam sem fazer nada.
- Apagar `vehicle:*` na etapa 3 é a única escrita no Valkey que não vem do worker.

### Offsets e erros

- `EnableAutoOffsetStore=false`: o worker chama `StoreOffset` só depois de o script retornar. O auto-commit envia apenas os offsets armazenados.
- `AutoOffsetReset=Earliest`: o padrão (`latest`) pularia o snapshot na primeira partida, quando o worker sobe antes de os tópicos existirem.
- **Erro de processamento** (Valkey indisponível, timeout, memória cheia, erro de script, evento ilegível, erro fatal do cliente): log com tópico, partição e offset, código de saída diferente de zero e fim do processo, sem armazenar o offset. O Kubernetes reinicia o pod. Nenhum evento com erro é pulado nem enviado a dead-letter.
- **Registro ignorado por regra** (tombstone, [ADR-0002](0002-view-model-delete-and-race.md); `u` ou `d` em `positions`, [ADR-0004](0004-source-and-cdc.md)): não é erro, e o offset é armazenado.
- **Erro não fatal do consumo** (por exemplo, tópico que ainda não existe): log e novo `Consume`.

### Valkey

Imagem oficial `valkey` com tag fixa, uma réplica com PVC, AOF `appendfsync always`, `maxmemory` definido e `maxmemory-policy noeviction`. Com a memória cheia, o script falha e vale a política de erro acima: o worker encerra e o evento é reprocessado no restart.

## Raciocínio

- Um re-snapshot é inofensivo: o `op=r` traz um carimbo maior ou igual, e o máximo o absorve.
- A etapa 2 do replay prova a idempotência ponta a ponta; a etapa 3, que o cache se reconstrói só com o Kafka.
- Offset depois do efeito faz do reprocessamento a única consequência de uma queda.
- Um caminho só para erro: o restart é o mecanismo que o case exige que funcione, e repetir dentro do processo o duplicaria.
- Com `appendfsync always`, um restart do Valkey não perde um efeito cujo offset já foi confirmado.

## Alternativas consideradas

| Alternativa | Por que não |
|---|---|
| `snapshot.mode=never`/`no_data` | perde as linhas anteriores ao connector |
| `always` ou snapshot incremental | ruído ou intercalação com o streaming, sem necessidade num banco pequeno |
| consumer group novo para o replay | deixa o antigo órfão e muda a configuração entre execuções |
| replay automático ao detectar cache vazio | exige marcador no cache e lógica de detecção |
| auto-store padrão | o offset pode ser confirmado antes do efeito |
| commit síncrono por mensagem | um round trip ao Kafka por evento, sem ganho de garantia |
| backoff dentro do processo | mais código (e perda de partições) para o que o restart já dá |
| pular o evento ou usar dead-letter | buraco silencioso na view, que o replay reproduz |
| Valkey sem persistência, RDB ou AOF `everysec` | escritas com offset já confirmado se perdem |
| eviction por LRU | removeria versões e marcas de delete |

## Trade-offs aceitos

- Um evento venenoso para o cache inteiro até ser corrigido.
- Uma indisponibilidade do Valkey vira crash loop, com o backoff do Kubernetes (até 5 minutos).
- Os tópicos crescem sem limite, e o replay é um procedimento manual.
- Um fsync por escrita limita a vazão ao disco.

## Onde esta decisão quebra

- Em produção, o histórico infinito ficaria caro: seria preciso reconstruir a partir de um snapshot do cache.
- Mudar a retenção de um tópico faz o replay deixar de ser idêntico, sem erro visível.
- A perda do volume do Valkey exige o replay manual.
- Um evento que não pode ser corrigido na origem exige avançar o offset à mão. Ele continua no log, e todo replay do offset 0 para nele de novo.

## Verificação

- TB-07 (restart): Kafka e Valkey reais, queda antes e depois da escrita. Visto falhar com o `StoreOffset` antes do efeito.
- TB-08 (replay): `just e2e`, com os defeitos de reset pulado e de campo derivado do processamento.
- TB-09 (snapshot → streaming) e a fase 0 do `just e2e`.
- Configuração do Valkey conferida no spike (`CONFIG GET`). Um teste de restart não distinguiria `always` de `everysec`, por isso não existe.
