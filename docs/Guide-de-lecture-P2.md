# Guide de lecture — ce qui a été construit en P2

*Version du 12/12/2026. Ce guide décrit uniquement ce qui existe dans le dépôt après P2 (cœur métier **hors ligne**). Pour les fondations (structure, SDK, garde-fous), lisez d'abord [`Guide-de-lecture-P1.md`](./Guide-de-lecture-P1.md).*

## 0. Comment utiliser ce guide

- **Comprendre vite** : sections 1 à 3 (10 minutes).
- **Lire le code** : suivez l'ordre de la section 5.
- **Vous convaincre que ça marche** : section 7, expériences sans risque (aucun cloud).
- **Un mot ne vous parle pas** : section 8.

Code et commentaires en **anglais**, documentation en **français**.

---

## 1. Où on en est, honnêtement

| Existe et est testé (hors ligne) | N'existe pas encore |
|---|---|
| Lecture et écriture du tableau Word (Open XML) | Aucune connexion à Teams, Graph, Azure |
| Politique de périmètre, de déclenchement, fenêtre d'**un** fil | Aucun appel à un vrai modèle |
| Extraction (contrat, parseur strict, extracteur MAF avec faux client) et **vérification en C#** | La conversion d'une activité Teams en `IncomingMessage` |
| Propositions, approbateurs, réservation atomique, expiration | La carte « Approve / Review » (P8) ; pour l'instant un simple texte |
| Les deux flux complets : **message → proposition** et **clic → écriture** | Le branchement de ces flux sur l'hôte (P3 → P5) |
| 254 tests, dont les **27 cas de recette hors ligne** × 5 essais | Les modes `live-model` et Teams de la recette (`NOT_RUN`) |

> ⚠️ **À retenir** : l'extracteur utilisé dans les tests est un **extracteur à règles**, écrit pour la recette. Il prouve que la **chaîne** est correcte (périmètre, vérification, abstention, approbation, écriture). Il ne dit **rien** de la qualité d'un vrai modèle.

Lancer `dotnet run` ne fait toujours rien d'observable : tout le cœur est piloté par les tests.

---

## 2. Les deux histoires que le code raconte

### Histoire 1 — un message arrive (`Flow/ThreadDecisionFlow.cs`)

```
Message ──► 1. Périmètre ?        hors liste / bot / invité        ──► SILENCE (0 Graph, 0 modèle)
        ──► 2. Déclencheur ?      pas de mention, passif désactivé ──► SILENCE (0 Graph, 0 modèle)
        ──► 3. Lire le fil (Graph) + lire le plan Word
                 fil incomplet ou ambigu ?                          ──► ABSTENTION
        ──► 4. Le MODÈLE propose des candidats   ──►  C# VÉRIFIE chaque candidat
                 extraction en échec ?                              ──► ABSTENTION
        ──► 5. Invalider les propositions en attente que le fil ne soutient plus
        ──► 6. Deux valeurs contradictoires ?                       ──► ABSTENTION
                 aucune différence avec le plan ?                   ──► SILENCE
        ──► 7. Déjà proposé (même ensemble de changements) ?        ──► SILENCE
        ──► 8. Relire le fil : a-t-il bougé ?                       ──► ABSTENTION
        ──► 9. Répondre DANS LE MÊME FIL avec une proposition sourcée
```

L'ordre va du **moins cher au plus cher** : on n'appelle Graph puis le modèle qu'en dernier recours. Et **le silence est la réponse par défaut** à chaque étape.

### Histoire 2 — quelqu'un clique « Approve » (`Flow/ApprovalFlow.cs`)

```
Clic ──► 1. Vérifier le clic       bon fil ? approbateur nommé ? proposition encore en attente ?
     ──► 2. Écritures activées ?   non → « proposition seule », rien ne bouge
     ──► 3. Réserver               Pending → Applying, atomique : UN seul gagnant
     ──► 4. Revérifier TOUT        plan inchangé ? preuves inchangées ? le fil soutient encore les mêmes changements ?
     ──► 5. Écrire                 une seule révision, garde de version côté service
     ──► 6. Confirmer dans le fil  un échec ici ne déclenche JAMAIS une 2ᵉ écriture
```

Chaque étape avant l'écriture peut tout arrêter. Après l'écriture, on ne rejoue jamais à l'aveugle.

---

## 3. Le principe qui organise tout

**Le modèle propose, C# vérifie.** Le modèle ne reçoit que les *libellés* des champs et les messages autorisés (auteurs pseudonymisés), jamais les valeurs du plan. Sa réponse n'est qu'une liste de **candidats** : « le champ *Beta launch* devient *November 10*, d'après les messages A0 et A1 ». C# vérifie ensuite que :

1. le champ existe dans le plan ;
2. les messages cités existent ;
3. la valeur est lisible (date, nombre, texte selon le **plan**, pas selon le modèle) ;
4. la valeur **apparaît dans un message cité** ;
5. aucune année n'est inventée ;
6. aucune annulation ni valeur contradictoire ne la contredit ;
7. elle diffère vraiment de la valeur actuelle.

Un candidat qui échoue à l'une de ces règles est jeté. Même un modèle qui « hallucine » ne peut donc pas produire une proposition.

---

## 4. Visite de l'arborescence (ce que P2 a ajouté)

```
src/PlanSync.TeamsSdkHost/
├─ Contracts/          Le vocabulaire commun (records, interfaces)
│    DecisionCandidates.cs   ThreadMessage, DecisionCandidate, PlanChange
│    Messages.cs             IncomingMessage, ThreadWindow, IThreadReader
│    Extraction.cs           IDecisionExtractor, ExtractionRequest/Result
│    PlanDocumentStore.cs    IPlanDocumentStore, erreurs, résultat d'écriture
│    ChangeProposal.cs       la proposition et ses états
│    Transport.cs            IThreadReplyTransport (répondre dans le fil)
│    CardClick.cs  PlanFieldKey.cs
├─ PlanDocument/       PlanTable · PlanTableReader · PlanTableWriter       (Open XML)
├─ Context/            ScopePolicy · TriggerPolicy · ThreadWindowBuilder
├─ Decisions/          ExtractionContract · ModelOutputParser · MafDecisionExtractor · FoundryAgentFactory
│                      RuleBasedExtractor (test) · DecisionAnalyzer · PlanValues · ChangeSetKey
├─ Approval/           ProposalStore · ClickVerifier · ProposalText
└─ Flow/               ThreadDecisionFlow · ApprovalFlow · ThreadAnalysisStep · FlowResults   (hôte)

tests/PlanSync.Tests/
├─ PlanDocumentTests · ContextTests · DecisionTests · ApprovalTests · FlowTests
├─ OfflineBenchmarkTests          ← la porte d'acceptation de P2 (27 cas)
└─ Support/                       les « faux » : fil, Word en mémoire, transport, modèle, horloge, banc d'essai
```

---

## 5. Ordre de lecture conseillé

| # | Fichier | Pourquoi le lire | Difficulté |
|---|---|---|---|
| 1 | `Contracts/DecisionCandidates.cs`, `ChangeProposal.cs` | Le vocabulaire : un candidat, un changement, une proposition. | Facile |
| 2 | `Flow/ThreadDecisionFlow.cs` | L'histoire 1, dans l'ordre (le commentaire en tête résume tout). | Facile |
| 3 | `Context/ScopePolicy.cs`, `TriggerPolicy.cs` | Les deux premiers filtres, très courts. | Facile |
| 4 | `Context/ThreadWindowBuilder.cs` | La frontière de confidentialité : ce que l'analyse a le droit de voir. | Moyen |
| 5 | `Decisions/DecisionAnalyzer.cs` | **Le cœur** : comment on vérifie les candidats du modèle. | Moyen |
| 6 | `Decisions/PlanValues.cs` | Dates / nombres : lecture et égalité. | Moyen |
| 7 | `Decisions/ModelOutputParser.cs`, `ExtractionContract.cs` | Le contrat avec le modèle, strict. | Moyen |
| 8 | `Decisions/MafDecisionExtractor.cs`, `FoundryAgentFactory.cs` | Le chemin réel du modèle (désactivé). | Moyen |
| 9 | `Approval/ClickVerifier.cs`, `ProposalStore.cs` | Qui peut approuver, et « une seule écriture ». | Moyen |
| 10 | `Flow/ApprovalFlow.cs` | L'histoire 2. | Moyen |
| 11 | `PlanDocument/PlanTable.cs`, `PlanTableWriter.cs` | Open XML : ce qu'on accepte, ce qu'on refuse. | Plus technique |
| 12 | `Decisions/RuleBasedExtractor.cs` | L'extracteur de test (à lire en sachant que c'est une contrefaçon). | Plus technique |

Pour les tests, commencez par `FlowTests.cs` (des histoires complètes, lisibles) puis `OfflineBenchmarkTests.cs`.

---

## 6. Les décisions de conception à connaître

- **Abstention plutôt que supposition** : fenêtre incomplète, ordre ambigu, plan illisible, extraction en échec, valeurs contradictoires → silence.
- **Preuve** : `SourceMessageIds` = les messages qui **contiennent** la valeur. Un « Agreed » est une *confirmation*, citée à part. La proposition retient la version du document et la révision de chaque message-preuve ; si un message est édité ou supprimé, elle devient périmée.
- **Un seul fil à la fois** : jamais de lecture d'un autre fil. Un test vérifie que le contenu du fil A n'apparaît jamais dans l'analyse du fil B.
- **Passif vs mention** : un déclencheur passif ne repropose pas une décision déjà utilisée comme preuve ; une mention explicite peut la reproposer.
- **Aucune réaction ne vaut approbation** : l'API de `ApprovalFlow` n'a que `ApproveAsync(CardClick)` et `Review(CardClick)` ; un test le vérifie par réflexion.
- **État en mémoire** : un redémarrage rend les cartes inertes (proposition inconnue) : échec **sûr**, jamais une écriture.
- **Autorisation avant état** : un non-approbateur reçoit la même réponse quel que soit l'état de la proposition.

Les raisons détaillées et les limites sont dans [`adr/0006-offline-core.md`](./adr/0006-offline-core.md).

---

## 7. Expériences sans risque

Toutes se lancent depuis la racine du dépôt, sans réseau, et ont été vérifiées.

### Expérience 1 — Tout vérifier

```powershell
dotnet test PlanSync.slnx
```
Attendu : `Réussi! - échec: 0, réussite: 254`.

### Expérience 2 — Voir la recette hors ligne

```powershell
dotnet test PlanSync.slnx --filter "FullyQualifiedName~OfflineBenchmarkTests"
```
Attendu : 29 tests (27 cas, un garde-fou sur le registre, un générateur de rapport).
Ouvrez ensuite `results/offline-results.csv` : 220 lignes, toutes `PASS`, **sans aucun contenu de message**, et la colonne `notes` rappelle `extractor=rule-based`.

### Expérience 3 — Voir que le test de sécurité mord vraiment (mutation)

Le but : prouver qu'un test échoue quand on casse la règle qu'il protège. **Après l'expérience, annulez toujours** avec `git restore src/`.

Dans `Approval/ClickVerifier.cs`, remplacez `if (!isApprover)` par `if (!isApprover && false)` (n'importe qui devient approbateur), puis :

```powershell
dotnet test PlanSync.slnx --filter "FullyQualifiedName~ApprovalTests|FullyQualifiedName~OfflineBenchmarkTests"
```
Attendu : plusieurs échecs (`Only_a_named_approver_can_approve`, `A_non_approver_learns_nothing…`, et le cas `P-unauthorized-click` de la recette…). Puis `git restore src/`.

### Expérience 4 — Un modèle qui invente une valeur

Dans `Decisions/DecisionAnalyzer.cs`, dans le bloc `if (stating.Length == 0)`, remplacez le `rejections.Add(...)` + `continue;` par `stating = sources;` (on ne vérifie plus que la valeur est dans les sources). Lancez :

```powershell
dotnet test PlanSync.slnx --filter "FullyQualifiedName~DecisionTests|FullyQualifiedName~FlowTests"
```
Attendu : `A_value_the_model_made_up_is_rejected_because_no_source_contains_it` et `A_wrong_model_answer_cannot_become_a_proposal` échouent. Puis `git restore src/`.

### Expérience 5 — La réservation atomique

Dans `Approval/ProposalStore.cs`, méthode `TryClaim`, remplacez `entry.State == ProposalState.Pending` par `entry.State is ProposalState.Pending or ProposalState.Applying` (une proposition « en cours » pourrait être réservée une seconde fois). Lancez :

```powershell
dotnet test PlanSync.slnx --filter "FullyQualifiedName~ApprovalTests"
```
Attendu : `Only_a_pending_proposal_can_be_claimed_and_only_once` et `Sixty_four_simultaneous_claims_produce_exactly_one_winner` échouent. Puis `git restore src/`.

### Expérience 6 — Ce que le Word change, exactement

```powershell
dotnet test PlanSync.slnx --filter "FullyQualifiedName~Writes_only_the_approved_value_cells|FullyQualifiedName~Applying_the_inverse"
```
Ces deux tests fabriquent en mémoire le Word synthétique (`LaunchPlanDocxBuilder`, même contenu que `benchmark/fixtures/Launch-plan.docx`, aucun fichier du disque n'est modifié) : seules les deux cellules approuvées changent (le titre, l'introduction et le pied de page sont intacts) ; appliquer les modifications inverses restaure chaque partie du document. `Reads_the_fields_of_the_real_benchmark_fixture` vérifie, lui, la vraie fixture.

---

## 8. Glossaire

| Mot | Sens |
|---|---|
| **Candidat** | Une décision que le modèle *croit* avoir vue. Pas encore fiable. |
| **Changement** (`PlanChange`) | Un candidat **vérifié** : champ, valeur actuelle, valeur proposée, messages-preuves. |
| **Proposition** | Un ensemble de changements publié dans le fil, avec sa version de document et ses révisions de preuve. |
| **Abstention** | Se taire parce que la situation est ambiguë, contradictoire ou illisible. |
| **Fenêtre autorisée** | Les seuls messages (un fil, 7 jours, 40 messages max) que l'analyse peut voir. |
| **Preuve / confirmation** | Preuve : message qui contient la valeur. Confirmation : « Agreed » qui l'approuve sans la répéter. |
| **Réservation** (*claim*) | Passage atomique `Pending → Applying` : une seule personne peut continuer. |
| **Extracteur à règles** | Un faux modèle déterministe pour tester la chaîne. Pas une mesure de qualité. |
| **Mutation** | Casser volontairement une règle pour vérifier qu'un test le détecte. |
| **Échec sûr** | En cas de doute ou de panne, on ne modifie rien. |

---

## 9. Et après ?

P3 (connexion Teams : `teams login`, enregistrement du bot, secrets par `dotnet user-secrets`) demande **votre accord explicite** et des valeurs de tenant que vous fournirez. Jusque-là, rien dans ce dépôt ne touche à un cloud.
