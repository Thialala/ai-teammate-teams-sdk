# Guide de lecture — ce qui a été construit en P3

*Version du 12/12/2026. Ce guide décrit uniquement ce qui existe dans le dépôt après P3 (connexion Teams en Socket Mode). Pour la structure et le cœur métier, lisez d'abord [`Guide-de-lecture-P1.md`](./Guide-de-lecture-P1.md) et [`Guide-de-lecture-P2.md`](./Guide-de-lecture-P2.md).*

## 1. Où on en est, honnêtement

| Prouvé | Pas encore prouvé |
|---|---|
| L'hôte se connecte à Teams en Socket Mode : régions **emea, amer, apac** `Ready` | La **reconnexion automatique** après une coupure réseau (seul l'arrêt/relance du processus est testé) |
| Une @mention reçoit une **réponse visible dans le fil**, y compris après redémarrage du processus et pour une réponse dans un fil | La déduplication sur une vraie double livraison (aucune ne s'est produite) |
| Un secret refusé donne un échec **propre** : une ligne, code de sortie 2, aucun secret ni jeton dans la sortie | Les refus (mauvais tenant, conversation personnelle, expéditeur non humain) ailleurs que sur du JSON synthétique |
| Les journaux de la sonde ne contiennent que verdict et identifiants | Les journaux du SDK en niveau `Information` (non audités, donc en `Warning`) |
| 268 tests | |

La sonde **ne lit rien** : elle répond par un texte fixe à une @mention et ne conserve ni texte, ni auteur.

> ⚠️ Une @mention envoyée **pendant que l'hôte est arrêté** n'est jamais livrée ensuite. C'est pour cela que les phases suivantes relisent le fil (Graph) au prochain déclencheur au lieu de compter sur chaque livraison.

## 2. Ce qui s'est passé pendant le test réel (pour comprendre le 401)

1. Première inscription (Entra seulement) : Entra donne un jeton, mais Teams répond **401** à la négociation Socket Mode. Le portail développeur Teams ne la connaît pas (`teams app get` et `teams app bot get` : 404).
2. Une nouvelle inscription créée par `teams app create --messaging-mode socket` est un **bot géré par Teams** : la connexion réussit.

Leçon : un identifiant Entra valide ne suffit pas. Pour Socket Mode, l'inscription doit être un bot Teams avec ce mode de livraison.

## 3. Ordre de lecture du code

| # | Fichier | Ce qu'il apprend |
|---|---|---|
| 1 | `Teams/ActivityDeduplicator.cs` | Un identifiant déjà vu récemment est ignoré. Pur C#, aucun SDK. |
| 2 | `Teams/ConnectivityProbePolicy.cs` | Les six raisons de se taire et l'unique raison de répondre. `Decide(...)` ne touche pas le SDK. |
| 3 | `Teams/ConnectivityProbe.cs` | `Describe` extrait cinq faits d'une `Activity` ; `Register` branche la politique sur `OnMessage` et répond dans le fil. |
| 4 | `SocketCredentialsCheck.cs` | Refuse de démarrer si une clé manque, en citant les **noms** seulement. |
| 5 | `SocketHost.cs` | Assemble : identifiants → sonde (si activée) → démarrage ; un échec de démarrage devient une ligne de journal et le code 2. |
| 6 | `SocketLifecycleLogging.cs` | Journalise région prête / déconnectée / reconnectée (région et statut, jamais de contenu). |
| 7 | `tests/PlanSync.Tests/TeamsDeliveryTests.cs` | Les 14 tests qui garantissent tout ce qui précède. |

## 4. Les six raisons de se taire (`ConnectivityProbePolicy`)

Dans cet ordre : pas d'identifiant d'activité → mauvais tenant → pas un canal → expéditeur qui n'est pas un humain → pas de @mention de cette application → déjà répondu. Sinon : **Reply**.

## 5. Expériences sans risque (aucun cloud)

```powershell
# Les tests de P3 seulement
dotnet test PlanSync.slnx --filter "FullyQualifiedName~TeamsDeliveryTests"

# Les clés de secrets présentes (noms seulement)
dotnet user-secrets list --project src/PlanSync.TeamsSdkHost | ForEach-Object { ($_ -split ' = ', 2)[0] }
```

## 6. Expérience avec le tenant (déjà réalisée, reproductible sur accord)

```powershell
dotnet run --project src/PlanSync.TeamsSdkHost --launch-profile PlanSync-Probe
```

Attendu : `[socket] Aggregate status: Ready.` puis, quand une personne **@mentionne** l'application dans un canal de l'équipe de test, une réponse **dans le fil** : *« PlanSync is connected. This was a connectivity check: nothing was read or analysed. »*. Le journal ne montre que `[probe] Activity <id>: Reply.` et `[probe] Replied in the thread. tenant=… team=… channel=…`. Lancez l'hôte **avant** de mentionner l'application, et une seule instance à la fois. Arrêtez avec Ctrl+C.

## 7. Vocabulaire

- **Socket Mode** : l'hôte ouvre lui-même une connexion WebSocket vers Teams ; pas d'adresse publique à exposer.
- **Bot géré par Teams** : bot dont l'inscription est tenue par Teams (`--teams-managed`), par opposition à un bot Azure.
- **Sonde (probe)** : réponse fixe qui prouve que le trajet Teams → hôte → Teams fonctionne, sans lire le message.
- **Déduplication** : ignorer une livraison déjà traitée (Teams peut livrer deux fois).
