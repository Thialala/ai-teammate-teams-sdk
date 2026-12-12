# PlanSync — Teams SDK et CLI · Ignite

Application « coéquipier » pour Microsoft Teams, en **C# / .NET 10**. Dans un canal standard, PlanSync repère une décision explicite qui contredit un plan de lancement Word, propose la modification **dans le même fil**, et ne l'applique qu'après le clic d'un approbateur vérifié. Sa qualité première : **savoir se taire**.

> Documents sources : [`PlanSync-TeamsSDK-Prompt.md`](./PlanSync-TeamsSDK-Prompt.md) (contraintes) et [`Guide-PlanSync-TeamsSDK-CLI.md`](./Guide-PlanSync-TeamsSDK-CLI.md) (conception, phases, recette).

## État d'avancement

> 📖 **Pour comprendre le code et les tests de P1 pas à pas : [`docs/Guide-de-lecture-P1.md`](./docs/Guide-de-lecture-P1.md).**

| Phase | Contenu | État |
|---|---|---|
| P0 | Cadrage, faisabilité, conflits | ✅ validé |
| **P1** | **Solution .NET, tests, fichiers de référence locaux** | ✅ **terminé** (voir `docs/adr/`) |
| P2 | Cœur métier hors Teams (lecture Word, extraction, comparaison) | à faire |
| P3 → P10 | Connexion Teams, RSC, fils, progression, approbation, mode passif, exploitation | à faire, une phase à la fois sur accord |

Aucun appel cloud n'est fait par défaut : l'application démarre en `Transport=Disabled`, ne se connecte à rien, n'écrit rien.

## Structure

**Deux projets .NET seulement** : l'application et ses tests (pourquoi : [`docs/adr/0001`](./docs/adr/0001-solution-structure.md)). Les modules sont des **dossiers avec leur propre namespace** dans le projet applicatif.

| Emplacement | Namespace | Rôle |
|---|---|---|
| `src/PlanSync.TeamsSdkHost/Contracts/` | `PlanSync.Contracts` | Vocabulaire partagé (records, énumérations, interfaces). N'utilise aucun module ni SDK. |
| `src/PlanSync.TeamsSdkHost/Teams/` | `PlanSync.Modules.Teams` | Adresse du fil, réponses en L2, cartes, clics (SDK Teams). |
| `src/PlanSync.TeamsSdkHost/Context/` | `PlanSync.Modules.Context` | Fenêtre autorisée d'**un** fil, liste autorisée tenant / équipe / canal. |
| `src/PlanSync.TeamsSdkHost/Decisions/` | `PlanSync.Modules.Decisions` | Extraction de candidats (MAF + Foundry) et comparaison typée en C#. |
| `src/PlanSync.TeamsSdkHost/PlanDocument/` | `PlanSync.Modules.PlanDocument` | Lecture/écriture du tableau Word (Open XML). |
| `src/PlanSync.TeamsSdkHost/Approval/` | `PlanSync.Modules.Approval` | Propositions, approbateurs, expiration, unicité de l'écriture. |
| `src/PlanSync.TeamsSdkHost/Progress/` | `PlanSync.Modules.Progress` | Indicateur de progression natif Teams et son repli en carte. |
| `src/PlanSync.TeamsSdkHost/` (fichiers à la racine) | `PlanSync.TeamsSdkHost` | Hôte : choisit le mode de livraison (Socket ou HTTPS) et assemble les modules. |
| `tests/PlanSync.Tests/` | `PlanSync.Tests` | Tests xUnit ; `Support/` contient le générateur du Word synthétique. |
| `benchmark/` | | Jeu de recette de référence (cas, contrat d'extraction, fixture Word, grille). |
| `appPackage/` | | Manifeste Teams de **référence** et règles de conformité. |
| `results/` | | Résultats mesurés (rien avant P2). |
| `docs/adr/` | | Décisions d'architecture : pourquoi, et ce qui reste à prouver. |

Règle d'or du code : le **modèle ne fait que proposer des candidats**. Tout le reste (comparaison, égalité de valeurs, autorisation, adresse du fil, écriture) est du C# déterministe et testé.

Règles de dépendance (vérifiées par `ArchitectureTests`) : un module n'utilise jamais un autre module ni l'hôte ; chaque SDK est confiné à ses dossiers (SDK Teams → `Teams/`, `Progress/`, hôte ; MAF/Azure → `Decisions/`, hôte ; Open XML → `PlanDocument/` seulement).

## Prérequis vérifiés

.NET SDK 10.0.400 (épinglé dans `global.json`), Node 24 et Teams CLI 3.1.0 (utiles à partir de P3), git.

## Commandes

```powershell
# Compiler et lancer tous les tests (hors ligne, aucun cloud)
dotnet test PlanSync.slnx

# Restauration strictement reproductible (utilise les fichiers packages.lock.json)
dotnet restore PlanSync.slnx --locked-mode

# Lancer l'hôte : mode sûr par défaut, ne se connecte à rien
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-Offline
```

Les fichiers de `benchmark/` sont versionnés et immuables : en cas de perte, `git restore benchmark/`.

Les profils `PlanSync-Socket` (pilote local) et `PlanSync-Https` (préparé, loopback seulement) existent dans `launchSettings.json` mais **ne doivent pas être lancés avant P3**.

## Ce que couvrent les tests de P1

| Fichier de test | Ce qu'il garantit |
|---|---|
| `SdkSurfaceTests` | Chaque méthode du SDK Teams 2.3.0 que nous utiliserons existe encore avec la bonne signature (plans, réponses en fil, clics de carte, Socket Mode). Une mise à jour qui casse l'API échoue ici, avec un message clair. |
| `HostSafetyTests` | Tout est désactivé par défaut ; le profil HTTPS refuse toute adresse non locale ; aucun identifiant dans les profils de lancement. |
| `ArchitectureTests` | Chaque dossier respecte son namespace, n'utilise aucun autre module et n'utilise que les SDK qui lui sont permis. Le détecteur est lui-même testé sur des exemples. |
| `FixtureIntegrityTests` | Le Word synthétique contient `Beta launch = November 3` et `Pilot regions = 3` ; les cas, le contrat d'extraction et la grille `NOT_RUN` sont cohérents. |
| `AppPackageTests` | Le manifeste de référence respecte les règles du pilote (portée `team`, un seul droit RSC, aucun `.All`). |
| `WorkspaceIsolationTests` | Aucun projet ne référence quoi que ce soit hors de ce workspace ; aucun dépôt imbriqué. |

## Secrets

Aucun secret n'est stocké dans le workspace, dans les profils de lancement ni dans les journaux. Les identifiants du bot iront dans `dotnet user-secrets` (profil utilisateur, hors dépôt) : voir [`docs/adr/0004`](./docs/adr/0004-identities-and-credentials.md).
