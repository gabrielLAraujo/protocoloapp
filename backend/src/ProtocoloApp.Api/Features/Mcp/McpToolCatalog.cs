using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace ProtocoloApp.Api.Features.Mcp;

/// <summary>The tools the connector lists (names, descriptions in pt-BR, JSON Schemas and hints).</summary>
public static class McpToolCatalog
{
    public const string GetDay = "get_day";
    public const string GetCycleSummary = "get_cycle_summary";
    public const string MarkTargets = "mark_targets";
    public const string SaveMorningCheckin = "save_morning_checkin";
    public const string SaveEveningCheckin = "save_evening_checkin";
    public const string LogCardio = "log_cardio";
    public const string AddDietDeviation = "add_diet_deviation";
    public const string RemoveDietDeviation = "remove_diet_deviation";
    public const string GetPlan = "get_plan";
    public const string SavePlanDraft = "save_plan_draft";
    public const string ActivatePlan = "activate_plan";
    public const string SetCycleDates = "set_cycle_dates";
    public const string GetSchedule = "get_schedule";
    public const string SetSchedule = "set_schedule";

    public const string Instructions = """
        ProtocoloApp: acompanhamento do protocolo de dieta, suplementos, treino e check-in do Gabriel.
        - Datas no fuso America/Sao_Paulo, formato yyyy-MM-dd; sem data = hoje.
        - Antes de marcar refeições ou itens do protocolo, chame get_day para saber as chaves (target_key) do dia.
        - O treino vem do Hevy e não se marca aqui; o cardio tem log_cardio; os check-ins têm as suas ferramentas.
        - O check-in da noite pode ser parcial (só água ou observação). Para somar água, leia o valor atual em get_day.
        - Campo omitido mantém o valor salvo; null apaga.
        - Para trocar a dieta, os suplementos ou o treino: get_plan, depois save_plan_draft com o documento inteiro (rascunho), confira
          problems e diff, e só então activate_plan. Mantenha as chaves das refeições e itens que continuam: marcas e horários seguem a chave.
        - Horários do dia (refeições, cardio, treino, check-ins): get_schedule e set_schedule.
        """;

    private const string DateProperty = """
        "date": { "type": "string", "pattern": "^\\d{4}-\\d{2}-\\d{2}$", "description": "Data yyyy-MM-dd (America/Sao_Paulo). Omitida = hoje." }
        """;

    public static IList<Tool> All { get; } =
    [
        Create(
            GetDay,
            "Ver o dia",
            "O plano de um dia com o estado de cada alvo (refeições, itens do protocolo com categoria, cardio, treino, check-ins), o check-in salvo, os desvios da dieta, a adesão da dieta e o progresso do dia.",
            "{ " + DateProperty + " }",
            [],
            readOnly: true),
        Create(
            GetCycleSummary,
            "Resumo do ciclo",
            "O ciclo do protocolo em andamento: início, data da atualização, dias que faltam, adesão da dieta, treinos e cardio feitos e previstos, itens do protocolo usados e perdidos, peso e médias do check-in.",
            "{}",
            [],
            readOnly: true),
        Create(
            MarkTargets,
            "Marcar refeições e itens",
            "Marca refeições (meal) e itens do protocolo (protocol_item) de um dia como feito, parcial, não fiz, ou limpa a marca. As chaves vêm de get_day. Treino, cardio e check-in não se marcam aqui.",
            "{ " + DateProperty + """
                , "marks": { "type": "array", "minItems": 1, "maxItems": 30, "items": { "type": "object", "properties": {
                    "target_type": { "type": "string", "enum": ["meal", "protocol_item"] },
                    "target_key": { "type": "string", "description": "Chave do alvo em get_day." },
                    "status": { "type": "string", "enum": ["done", "partial", "missed", "clear"], "description": "done = feito, partial = parcial, missed = não fiz, clear = limpar a marca." },
                    "reason": { "type": "string", "enum": ["no_appetite", "no_time", "felt_sick", "free_meal", "other", "ran_out"], "description": "Só com partial ou missed. ran_out (acabou) só para protocol_item." },
                    "note": { "type": "string", "maxLength": 500 }
                  }, "required": ["target_type", "target_key", "status"] } } }
                """,
            ["marks"],
            idempotent: true),
        Create(
            SaveMorningCheckin,
            "Check-in da manhã",
            "Salva o check-in da manhã: qualidade do sono, disposição ao acordar, intestino e peso. Campo omitido mantém o valor salvo; a parte precisa ficar completa (sono, disposição e intestino).",
            "{ " + DateProperty + """
                , "sleep_quality": { "type": "integer", "minimum": 1, "maximum": 5, "description": "Qualidade do sono, 1 a 5." },
                  "energy_wake": { "type": "integer", "minimum": 1, "maximum": 5, "description": "Disposição ao acordar, 1 a 5." },
                  "bowel": { "type": "string", "enum": ["normal", "loose", "constipated"], "description": "Intestino: normal, solto (loose) ou preso (constipated)." },
                  "weight_kg": { "type": ["number", "null"], "minimum": 30, "maximum": 300, "description": "Peso em kg (opcional). null apaga." } }
                """,
            [],
            idempotent: true),
        Create(
            SaveEveningCheckin,
            "Check-in da noite",
            "Salva o check-in da noite: disposição no dia, ansiedade, água, estresse, psicológico e observações. Com disposição ou ansiedade vira o check-in completo (precisa de disposição, ansiedade e água); só água ou observação fica parcial. Campo omitido mantém o valor salvo; null apaga.",
            "{ " + DateProperty + """
                , "energy_day": { "type": ["integer", "null"], "minimum": 1, "maximum": 5, "description": "Disposição no dia, 1 a 5." },
                  "anxiety": { "type": ["integer", "null"], "minimum": 1, "maximum": 5, "description": "Ansiedade, 1 a 5." },
                  "water_l": { "type": ["number", "null"], "minimum": 0, "maximum": 15, "description": "Água total do dia em litros." },
                  "stress": { "type": ["integer", "null"], "minimum": 0, "maximum": 10, "description": "Estresse, 0 a 10." },
                  "mood": { "type": ["integer", "null"], "minimum": 1, "maximum": 5, "description": "Psicológico, 1 a 5." },
                  "note": { "type": ["string", "null"], "maxLength": 2000, "description": "Observações do dia." } }
                """,
            [],
            idempotent: true),
        Create(
            LogCardio,
            "Registrar cardio",
            "Marca o cardio do dia como feito (com minutos), parcial, não fiz, ou limpa a marca. O dia precisa ter cardio no protocolo.",
            "{ " + DateProperty + """
                , "status": { "type": "string", "enum": ["done", "partial", "missed", "clear"] },
                  "minutes": { "type": ["integer", "null"], "minimum": 0, "maximum": 300, "description": "Minutos feitos (com done). Omitido mantém os salvos." },
                  "reason": { "type": "string", "enum": ["no_appetite", "no_time", "felt_sick", "free_meal", "other"], "description": "Só com partial ou missed." },
                  "note": { "type": "string", "maxLength": 500 } }
                """,
            ["status"],
            idempotent: true),
        Create(
            AddDietDeviation,
            "Registrar desvio da dieta",
            "Registra algo comido fora do plano. Conta na adesão da dieta. Devolve o id do desvio.",
            "{ " + DateProperty + """
                , "description": { "type": "string", "minLength": 1, "maxLength": 200, "description": "O que foi comido." },
                  "meal_key": { "type": "string", "description": "Refeição do plano trocada (chave em get_day). Omitida = refeição fora do plano." },
                  "time": { "type": "string", "pattern": "^\\d{2}:\\d{2}$", "description": "Horário HH:mm." },
                  "quantity": { "type": "string", "maxLength": 60, "description": "Quantidade (ex.: 2 fatias)." } }
                """,
            ["description"]),
        Create(
            RemoveDietDeviation,
            "Apagar desvio da dieta",
            "Apaga um desvio da dieta pelo id (ids em get_day).",
            """{ "id": { "type": "string", "format": "uuid" } }""",
            ["id"],
            destructive: true,
            idempotent: true),
        Create(
            GetPlan,
            "Ver o plano",
            "O documento do protocolo (dieta, suplementos e compostos, cardio, orientações) ou da ficha de treino ativa, ou de uma versão pelo plan_id, com a lista de rascunhos abertos. Num rascunho, problems lista o que impede a ativação.",
            """
                { "kind": { "type": "string", "enum": ["protocol", "workout"], "description": "protocol = dieta e protocolo; workout = ficha de treino." },
                  "plan_id": { "type": "string", "format": "uuid", "description": "Uma versão específica (rascunho, ativa ou arquivada). Omitido = a ativa." } }
                """,
            ["kind"],
            readOnly: true),
        Create(
            SavePlanDraft,
            "Salvar rascunho do plano",
            "Salva o documento inteiro do protocolo ou do treino como rascunho (nada muda no dia até activate_plan). Sem plan_id cria um rascunho novo; com plan_id substitui o documento de um rascunho. Devolve o plan_id, problems (o que impede a ativação) e o diff contra a versão ativa. "
                + "Documento do protocolo (camelCase, como em get_plan): phaseName, updateDate (yyyy-MM-dd ou null), billingDate, meals [{key, label, notes, items [{food, grams, alternatives []}]}], items [{key, category (supplement|compound|hormone|thermogenic|sleep_optional), name, doseText, timing (any|fasting|after_meal|before_bed|pre_workout|intra_workout|post_workout|with_meal:<key da refeição>), schedule {type: daily|weekdays (days mon..sun)|every_n_days (n, anchor)|training_days_only|off_days_only}}], cardio {sessionsPerWeek, daily, durationMin, intensity, preferredTime}, guidelines [{kind: water_min_l|free_meals_per_week (value) ou text (text)}], trainingSplitNote. "
                + "Documento do treino: rotation {type: sequence (items, anchor) ou fixed_weekdays (map mon..sun -> key do dia ou off)}, days [{key, name, notes, exercises [{key, name, exerciseId?, sets [{repsMin, repsMax, technique?}], restSeconds?, technique?}]}]. O nome do dia igual ao título da rotina no Hevy liga o treino importado ao dia.",
            """
                { "kind": { "type": "string", "enum": ["protocol", "workout"] },
                  "document": { "type": "object", "description": "O documento inteiro do plano (camelCase), no formato descrito acima." },
                  "plan_id": { "type": "string", "format": "uuid", "description": "Rascunho a substituir. Omitido = rascunho novo." },
                  "new_exercises": { "type": "array", "maxItems": 200, "description": "Só treino: grupo muscular dos exercícios que ainda não existem no app (os outros são ligados pelo nome).", "items": { "type": "object", "properties": {
                      "name": { "type": "string", "minLength": 1, "maxLength": 200 },
                      "group": { "type": "string", "enum": ["chest", "back", "shoulders", "biceps", "triceps", "quads", "hamstrings", "glutes", "calves", "abs", "forearms", "lower_back", "mobility", "other"] }
                    }, "required": ["name"] } } }
                """,
            ["kind", "document"]),
        Create(
            ActivatePlan,
            "Ativar o plano",
            "Ativa um rascunho salvo com save_plan_draft: ele passa a valer no dia e a versão ativa do mesmo tipo é arquivada. Recusa um rascunho com problems. cycle_start define o início do ciclo (padrão: agora).",
            """
                { "plan_id": { "type": "string", "format": "uuid" },
                  "cycle_start": { "type": "string", "pattern": "^\\d{4}-\\d{2}-\\d{2}$", "description": "Início do ciclo, yyyy-MM-dd. Omitido = agora." } }
                """,
            ["plan_id"],
            destructive: true,
            idempotent: true),
        Create(
            SetCycleDates,
            "Datas do ciclo",
            "Muda a data da próxima atualização e/ou da mensalidade do protocolo ativo. O ciclo de atualização acompanha a nova data. Campo omitido mantém; null apaga.",
            """
                { "update_date": { "type": ["string", "null"], "pattern": "^\\d{4}-\\d{2}-\\d{2}$", "description": "Próxima atualização, yyyy-MM-dd." },
                  "billing_date": { "type": ["string", "null"], "pattern": "^\\d{4}-\\d{2}-\\d{2}$", "description": "Mensalidade, yyyy-MM-dd." } }
                """,
            [],
            idempotent: true),
        Create(
            GetSchedule,
            "Ver os horários",
            "Os horários salvos de cada slot (refeições, itens com horário próprio, cardio, treino, check-ins) em dia de treino e de descanso, com os lembretes, e os slots que o protocolo ativo usa (plan_slots). O slot de uma refeição é meal_<key da refeição>.",
            "{}",
            [],
            readOnly: true),
        Create(
            SetSchedule,
            "Mudar os horários",
            "Grava o horário de um ou mais slots (chaves em get_schedule) em dia de treino, de descanso ou nos dois. reminder_enabled omitido mantém o salvo (slot novo: ligado).",
            """
                { "slots": { "type": "array", "minItems": 1, "maxItems": 40, "items": { "type": "object", "properties": {
                    "slot": { "type": "string", "description": "Chave do slot (ex.: meal_meal_1, cardio, workout, checkin_morning, checkin)." },
                    "day_type": { "type": "string", "enum": ["training", "off", "both"], "description": "Padrão: both." },
                    "time": { "type": "string", "pattern": "^\\d{2}:\\d{2}$", "description": "HH:mm." },
                    "reminder_enabled": { "type": "boolean" }
                  }, "required": ["slot", "time"] } } }
                """,
            ["slots"],
            idempotent: true),
    ];

    private static Tool Create(
        string name,
        string title,
        string description,
        string properties,
        string[] required,
        bool readOnly = false,
        bool destructive = false,
        bool idempotent = false)
    {
        var requiredJson = JsonSerializer.Serialize(required);
        var schema = $$"""{ "type": "object", "properties": {{properties}}, "required": {{requiredJson}}, "additionalProperties": false }""";
        using var document = JsonDocument.Parse(schema);
        return new Tool
        {
            Name = name,
            Title = title,
            Description = description,
            InputSchema = document.RootElement.Clone(),
            Annotations = new ToolAnnotations
            {
                Title = title,
                ReadOnlyHint = readOnly,
                DestructiveHint = destructive,
                IdempotentHint = idempotent || readOnly,
                OpenWorldHint = false,
            },
        };
    }
}
