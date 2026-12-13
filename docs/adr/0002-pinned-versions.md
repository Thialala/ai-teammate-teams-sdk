# ADR 0002 — Versions épinglées et statut des préversions

**Statut :** accepté (P1). Vérifié le 12/12/2026.

## Décision
Toutes les versions sont centralisées dans `Directory.Packages.props` (aucune version dans les `.csproj`). Chacun des deux projets a un fichier `packages.lock.json` : `dotnet restore --locked-mode` échoue si une dépendance dérive. `nuget.config` ne garde que nuget.org. Le SDK .NET est épinglé dans `global.json` (10.0.400, mise à jour de correctif seulement).

| Composant | Version | Statut | Remarque |
|---|---|---|---|
| .NET SDK | 10.0.400 | stable | cible `net10.0` |
| Teams SDK `Microsoft.Teams.Apps` | **2.3.0** | stable, mais **Socket Mode** (`ExperimentalTeamsSocketMode`) et **API de plan** (`ExperimentalTeamsPlan`) sont marqués expérimentaux dans le SDK | Ligne 2.3.x uniquement. L'ancienne ligne `Microsoft.Teams.Api` / `Plugins.AspNetCore` (2.0.9) ne doit **pas** être mélangée. |
| Teams CLI `@microsoft/teams.cli` | **3.1.0** | stable (dernière version publiée sur npm) | offre `--messaging-mode socket` |
| Microsoft Agent Framework `Microsoft.Agents.AI` | 1.29.0 | stable | |
| `Microsoft.Agents.AI.Foundry` | 1.29.0-preview.261207.1 | **préversion seulement** | inférence directe via `AIProjectClient.AsAIAgent` : aucune ressource d'agent créée côté serveur |
| `Azure.AI.Projects` / `Azure.Identity` | 3.0.0 / 1.21.0 | stable | |
| `OpenAI` / `Microsoft.Extensions.AI.OpenAI` | 2.15.0 / 11.0.1 | stable | déjà présents comme dépendances de Microsoft Agent Framework ; référencés directement (mêmes versions) depuis P6 pour le mode `ApiKey` (ADR 0010) |
| `DocumentFormat.OpenXml` | 3.5.1 | stable | |
| xUnit / runner / Test SDK | 2.9.3 / 4.0.2 / 18.13.0 | stable | |

## Combinaisons prises en charge (à connaître)
- Socket Mode : préversion publique, **bots nouvellement créés uniquement**, **non distribuable** via le Teams Store, 4 connexions par région au maximum, 25 s pour répondre à une activité. Recommandé pour le développement local seulement ; HTTPS pour la production.
- Plans et étapes : API du SDK expérimentale ; un plan arrêté par l'utilisateur renvoie ensuite un conflit 409 (aucune relance).
- Les avertissements d'API expérimentale sont déclarés **explicitement et localement** : `#pragma warning disable <id>` dans les seuls fichiers concernés (aujourd'hui `SocketHost.cs` et `SocketLifecycleLogging.cs` pour `ExperimentalTeamsSocketMode`, `Progress/SdkProgressPlan.cs` pour `ExperimentalTeamsPlan` depuis P7), jamais en `NoWarn` global du projet.

## Conséquences
- `SdkSurfaceTests` épingle les signatures utilisées : une montée de version qui les change échoue immédiatement.
- Toute montée de version se fait par décision explicite, jamais automatiquement.
