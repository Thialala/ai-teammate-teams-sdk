# ADR 0001 — Structure de la solution

**Statut :** accepté (P1), **révisé le 12/12/2026**. La première version (un projet .NET par module, 11 projets) a été remplacée par **2 projets**.

## Contexte
Le prompt impose une solution *modulaire* (Host, Contracts, Teams, Context, Decisions, PlanDocument, Approval, Progress), autonome, sans projet frère, testable hors ligne. Le §7 du guide liste `src/PlanSync.Contracts/` et `src/PlanSync.Modules.*/` comme emplacements ; il ne dit pas qu'un module doit être un projet .NET.

La première version créait un projet par module. Mesuré à la fin de P1 :
- 6 projets sur 11 ne contenaient **aucune ligne de C#** (un `.csproj`, un README, un lock file) ;
- le code réel tenait en ~250 lignes de contrats et ~190 lignes d'hôte ;
- un build propre de toute la solution prenait 6 s : le coût n'était pas le temps, mais la cérémonie (11 `.csproj`, 11 lock files, des références à maintenir, un projet de tests qui en référençait 6).

Ce que des projets séparés apportent : (1) le compilateur interdit à un module d'en utiliser un autre ; (2) chaque paquet n'est visible que du module qui le référence. Mais l'hôte référence tous les modules et le livrable est un seul exécutable : aucune isolation au déploiement.

## Décision
- **Deux projets** : `src/PlanSync.TeamsSdkHost` (toute l'application) et `tests/PlanSync.Tests`.
- Les modules sont des **dossiers avec leur namespace** :

| Dossier | Namespace | SDK autorisé |
|---|---|---|
| `Contracts/` | `PlanSync.Contracts` | aucun |
| `Teams/` | `PlanSync.Modules.Teams` | SDK Teams |
| `Context/` | `PlanSync.Modules.Context` | aucun |
| `Decisions/` | `PlanSync.Modules.Decisions` | Agent Framework, `Microsoft.Extensions.AI`, Azure (Foundry) |
| `PlanDocument/` | `PlanSync.Modules.PlanDocument` | Open XML |
| `Approval/` | `PlanSync.Modules.Approval` | aucun |
| `Progress/` | `PlanSync.Modules.Progress` | SDK Teams |
| racine et `Flow/` (hôte) | `PlanSync.TeamsSdkHost`, `PlanSync.TeamsSdkHost.Flow` | SDK Teams, Agent Framework, Azure |

*(P2 : `Flow/` ajouté dans l'hôte pour l'orchestration, voir ADR 0006 ; `Microsoft.Extensions.AI` confiné comme Agent Framework.)*

- Règles, vérifiées par `tests/PlanSync.Tests/ArchitectureTests.cs` : (1) le namespace d'un fichier correspond à son dossier ; (2) un module n'utilise jamais un autre module ni l'hôte, et `Contracts` n'utilise aucun module ; (3) chaque SDK est confiné aux dossiers ci-dessus.
- Le **modèle ne reçoit aucun outil** : l'écriture est du code C# déclenché par un clic vérifié, hors de sa portée (inchangé).
- Les transports (réponse en fil, progression, lecture Graph, accès au fichier) restent des **interfaces dans `Contracts/`**, avec des implémentations remplaçables : faux transports pour les tests hors ligne de P2, vrais en P3–P8 (inchangé).
- Les outils de test (générateur du Word synthétique, recherche de la racine du workspace) vivent dans `tests/PlanSync.Tests/Support/`. Le projet `FixtureBuilder` est supprimé : les fichiers de `benchmark/` sont versionnés.

## Ce qui est perdu (assumé)
- La garantie du **compilateur** est remplacée par un **scan de texte** : moins strict (réflexion ou nom construit dynamiquement passent). Vérifié : un `using DocumentFormat.OpenXml` ajouté dans `Decisions/` compile, mais fait échouer `ArchitectureTests` (`must not use the Open XML`).
- `internal` ne protège plus d'un module à l'autre (même assembly). Seul le test d'architecture le fait.
- Tous les paquets sont visibles de tout le code à la compilation.

## Quand repasser à plusieurs projets
Quand une douleur réelle apparaît : un second hôte qui réutilise le cœur, le besoin d'isoler l'API en préversion du SDK Teams (un cœur sans aucune référence au SDK), ou une équipe plus grande. Extraire un dossier en projet revient à déplacer le dossier, ajouter un `.csproj` et une `ProjectReference` ; les règles du test d'architecture indiquent déjà les dépendances permises.

## Conséquences
- `dotnet test` suffit pour vérifier la logique métier sans réseau.
- Le test `WorkspaceIsolationTests` interdit toute référence hors du workspace.
- Les propositions sont **en mémoire et jetables** (voir ADR 0003) : on n'ajoute ni base de données ni infrastructure.
