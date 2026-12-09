# Visual esportivo sóbrio — Design

## Intenção

O Gabriel acha o visual atual "muito arcade, pouco profissional" (anel grosso, círculos pretos chapados, negrito em
tudo). O app é o pilar **físico** de uma família de apps pessoais (outras partes da vida terão apps próprios), então o
visual novo deve ser uma **base reaproveitável**: mesma fonte, espaçamento, componentes e temas; cada app troca só a cor
de destaque. Ele escolheu a direção **C · Esportivo sóbrio** do canvas "Protocolo — direções visuais".

## Objetivos

- Trocar a linguagem visual do app inteiro, nos temas claro e escuro, sem mudar fluxos, dados nem servidor.
- Hoje reorganizada como no protótipo: pendentes em cima, feitas recolhidas embaixo ("Mostrar todas"), números da semana
  no rodapé com um "o que melhorou".
- Correções rápidas de UX vistas na revisão das telas (lista abaixo).

## Não objetivos

- Reorganizar o Resumo em grupos (fica no backlog, fase 2).
- Comparação de fotos (spec própria, `2026-11-20-comparacao-fotos-design.md`).
- Logo novo.

## Abordagens

- **Trocar os tokens + ajustar componentes (escolhida):** o app já usa só tokens (`src/index.css` + Tailwind `@theme`) e
  componentes base (`src/ui`). Mudar os valores e os poucos componentes muda o app inteiro com risco baixo.
- Reescrever telas uma a uma: mais controle, muito mais custo e risco de divergência. Descartada.
- Biblioteca de componentes externa: troca de dependência sem ganho para um usuário. Descartada.

## Direção visual

**Paleta claro:** página `#FFFFFF`, superfície `#FFFFFF`, elevada `#F5F7FA`, tinta `#0B1B3A` (azul-marinho), secundário
`#4B5563`, linha `#E4E7EC`, borda de controle `#7C8A9E`, destaque cobalto `#1D4ED8`, fundo suave `#EAF0FD`, texto sobre o
destaque `#FFFFFF`; estados mantidos (ok `#13773A`, aviso `#A54B08`, perigo `#B91C1C`).

**Paleta escuro:** página `#0A0F1C`, superfície `#0F1626`, elevada `#151E31`, tinta `#E8ECF4`, secundário `#9AA6BA`,
linha `#1F2A40`, borda de controle `#5E6B82`, destaque `#6E9BFF`, fundo suave `#14224A`, texto sobre o destaque
`#071233`; estados como hoje no escuro.

Todos os pares passam AA (o `contrast.test.ts` continua valendo; ajuste de um tom é aceitável, registrado aqui).

**Tipografia:** Inter no texto (como hoje). **Space Grotesk** (variável, empacotada com `@fontsource-variable/space-grotesk`,
latin e latin-ext, como a Inter) só para título de tela e números de destaque. Escala: título de tela 28/34 bold −0,03em;
número de destaque 40/44 bold; número de métrica 22/28 bold; o resto igual. Números sempre tabulares.

**Forma:** raio 4 nos controles, 6 nos cartões, 12 nas folhas; bordas de 1 px; quase sem sombra (só folhas e diálogos).
Barras de progresso finas (4 px), retas. O anel de progresso sai: vira número grande + barra.

**Cor com critério:** destaque só em ação principal, aba ativa, barra de progresso, link e marca de "feito". Marcar item:
círculo de contorno fino cinza; feito: ícone de check na cor de destaque (sem círculo preto cheio). Títulos e ícones em
tinta/secundário.

**Família de apps:** o destaque fica num único token (`--accent` e derivados); o README do front explica que outro app
reaproveita a base trocando só esse grupo.

## Telas

- **Cabeçalho:** "Protocolo · Físico", sincronização discreta.
- **Hoje:** data em caixa alta pequena + título "Hoje"; "Sequência N dias" com rótulo (substitui o selo com chama);
  cartão de progresso (número grande, "de N tarefas", barra, próxima tarefa com "Marcar feito"); Água; **Pendentes**
  (por horário) e **Feitas · N** recolhidas (mostra 2 + "Mostrar todas"); rodapé com Dieta / Treinos / Peso no ciclo
  (peso só se houver duas pesagens; senão a terceira coluna mostra água ou some).
- **Demais telas:** só herdam tokens e componentes.

## Correções rápidas

1. Histórico do Treino: título "Treino A - Exemplo (Treino A - Exemplo)" mostra o nome uma vez; o título do Hevy só
   aparece quando difere do dia.
2. Evolução de carga com uma sessão: em vez do gráfico com um ponto, uma linha "66,7 kg · 21/11 · 1 sessão"; com 2+,
   gráfico com a variação no ciclo ("+3,5 kg").
3. Seções sem dados (ex.: "Força por grupo") viram uma linha curta ou somem, sem cartão vazio.
4. Cabeçalho de Hoje sem quebra apertada: setas de dia ao lado do título, data numa linha.

## Restrições

- Regras do `CLAUDE.md`; UI em pt-BR; só front; offline (fontes empacotadas); acessibilidade mantida (alvos 44 px,
  contraste AA, foco visível).
- Testes de componentes e E2E podem depender de textos e papéis: manter os nomes acessíveis; o selo de sequência e o
  anel saem, então ajustar os testes que os usam.
- As capturas do `screens.spec.ts` mostram o resultado no CI.

## Fica para o builder

- Ícones (manter o conjunto atual, traço mais fino se der).
- Ajuste fino de espaçamentos por tela, mantendo a grade de 4 px.
