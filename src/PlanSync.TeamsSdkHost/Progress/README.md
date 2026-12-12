# Module Progress

**Rôle :** `IProgressPlan` : l'indicateur de progression natif de Teams (plans et étapes, préversion) au-dessus de l'API expérimentale du SDK, avec un repli qui liste les trois étapes dans la carte si le plan natif n'est pas disponible.

**Ne fait jamais :** afficher une étape qui ne correspond pas à un vrai travail ; laisser un plan sans clôture ; republier ou réessayer après un `409 PlanConflict` (bouton Stop de l'utilisateur).

Étapes : `read-plan` « Checked the launch plan », `compare` « Compared it with the conversation », `prepare` « Prepared suggested updates ».

| Phase | Contenu prévu |
|---|---|
| P7 | `SdkProgressPlan` (`Plan.CreateFromContext`), `CardProgressFallback`, tests de clôture et de Stop |

Dépend de : `Contracts`, `Microsoft.Teams.Apps`. N'utilise jamais un autre module (vérifié par `ArchitectureTests`).
