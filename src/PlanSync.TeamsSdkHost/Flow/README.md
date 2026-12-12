# Flow (hôte) : le chef d'orchestre

**Rôle :** enchaîner les modules dans l'**ordre sûr**. C'est le seul endroit qui connaît à la fois `Context`, `Decisions`, `Approval` et les interfaces de document / transport. Les modules, eux, ne se connaissent pas entre eux.

| Fichier | Rôle |
|---|---|
| `ThreadDecisionFlow.cs` | **Message → proposition.** Périmètre → déclencheur → lecture du fil → lecture du plan → extraction → vérification → invalidation des propositions périmées → décision (conflit : abstention ; aucune différence : silence) → dédoublonnage → relecture du fil avant de parler → publication **dans le même fil**. |
| `ApprovalFlow.cs` | **Clic → écriture.** Vérification du clic → écritures activées ? → réservation atomique → **revérification complète** (plan, fil, révisions, nouvelle extraction) → écriture avec garde de version côté service → confirmation. Expose seulement `ApproveAsync` et `Review` : aucun point d'entrée pour une réaction ou un texte. |
| `ThreadAnalysisStep.cs` | Étape partagée : lire la fenêtre autorisée, extraire (auteurs pseudonymisés, libellés seulement), vérifier. Utilisée par les deux flux. |
| `FlowResults.cs` | Le résultat de chaque flux, avec sa **raison** (des codes, jamais de contenu) pour tester et mesurer sans lire les journaux. `FlowOutcome` : `Silent`, `Abstain`, `Proposal`, `Invalidate`. `ApprovalOutcome` : `Written`, `Refused`, `WritesDisabled`, `Invalidated`, `NotVerifiable`. |

Principe : **la réponse par défaut, à chaque étape, est le silence.** On ne parle que pour une différence vérifiée et sourcée.

Ce code n'est **pas encore branché** à Teams : les activités Teams → `IncomingMessage`, la sérialisation par fil et la carte arrivent en P3 → P5 et P8. Les 254 tests le pilotent avec des faux.

Espace de noms : `PlanSync.TeamsSdkHost.Flow` (hôte, donc autorisé à utiliser tous les modules).
