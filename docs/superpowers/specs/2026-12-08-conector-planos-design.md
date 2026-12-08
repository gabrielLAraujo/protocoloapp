# Conector do Claude: planos e horários — Design

Pedido e aprovado pelo Gabriel em 08/12, com OK para o merge na `main`: controlar o protocolo, o treino e os horários do dia
pelo chat do Claude, sem passar pela tela de importação de PDF. Complementa o conector de 05/12
(`2026-12-05-conector-claude-design.md`), que só registrava o dia.

## Regras

- **Mesmas regras da tela de revisão e da ativação.** O rascunho passa pelo `Normalize` de `PlanEndpoints` (leitura e limites
  de tamanho); a ativação é `PlanActivation.ActivateAsync` (validação completa, criação de exercícios novos, arquivamento da
  versão anterior, ciclo de atualização). Nada novo no front: os aparelhos recebem as versões pelo pull.
- **Rascunho primeiro, ativação depois.** Salvar não muda o dia; só `activate_plan` muda.
- **Sem PDF próprio.** `plan_versions.source_file_id` é obrigatório (FK para `files`). O rascunho do conector aponta para o
  arquivo da versão atual do mesmo tipo (a ativa; sem ativa, a mais recente). Sem nenhuma versão daquele tipo o conector
  recusa (`no_base_version`): o primeiro plano entra pelo app. Sem migration.
- **Horários pelo sync.** `set_schedule` grava `schedule_slot` pelo `SyncPushService`, como um aparelho, reaproveitando o id
  da linha viva do (slot, tipo de dia).
- Conteúdo de domínio nunca em log (o log do conector já guarda só nome, resultado e duração).

## Ferramentas

| Ferramenta | O que faz |
| --- | --- |
| `get_plan` | Documento do protocolo ou do treino ativo (ou de uma versão por `plan_id`), rascunhos abertos e, num rascunho, `problems`. |
| `save_plan_draft` | Salva o documento inteiro como rascunho novo, ou substitui um rascunho (`plan_id`). Treino: liga exercícios pelo nome e aceita `new_exercises` (nome e grupo). Devolve `problems` e o diff contra a ativa. |
| `activate_plan` | Ativa o rascunho; `cycle_start` opcional (padrão: agora). Recusa com `invalid_plan` quando há erros. |
| `set_cycle_dates` | Data da próxima atualização e/ou da mensalidade do protocolo ativo; o ciclo acompanha. Omitido mantém, `null` apaga. |
| `get_schedule` | Horários salvos (treino e descanso, lembrete) e os slots que o protocolo ativo usa. |
| `set_schedule` | Grava horários de slots em dia de treino, de descanso ou nos dois. |

O documento segue o formato de `PlanDocuments` (camelCase), o mesmo que `get_plan` devolve. Chaves de refeições e itens que
continuam devem ser mantidas: marcas de adesão e horários seguem a chave (`meal_<key>` é o slot de uma refeição).

## Testes

`McpPlanToolsTests` (integração): leitura do protocolo ativo; rascunho + ativação trocando os alvos do dia e apontando para o
arquivo da versão anterior; rascunho com erro salvo mas não ativado; substituição de rascunho e recusa depois de ativo; treino
sem versão base e com exercício novo criado no grupo pedido; datas do ciclo; horários com uma linha por slot e tipo de dia.
