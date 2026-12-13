# Module Teams

**Rôle :** tout ce qui touche au SDK Teams côté canal : lire l'adresse d'un fil depuis une Activity authentifiée, répondre en L2 sous la racine, publier cartes et clics.

**Ne fait jamais :** laisser le modèle choisir une adresse ; publier au niveau du canal si la racine est absente ; utiliser le « dernier contexte reçu » d'un autre fil.

| Phase | Contenu |
|---|---|
| **P3 (fait)** | `ConnectivityProbe` (réponse fixe à une @mention, dans le fil), `ConnectivityProbePolicy` (décision pure, sans SDK), `ActivityDeduplicator` (rejeu). La sonde est désactivée par défaut et ne lit aucun contenu. Voir ADR 0007. |
| **P4 (préparé)** | `InboundMessageReader` : `Activity` → `IncomingMessage`. Il lit le tenant, l'équipe (`team.aadGroupId`, le GUID attendu par Graph), le canal, la racine du fil (`replyChain.id`), l'adresse de service et le type d'expéditeur. S'il manque un élément, il rejette le message avec une raison, sans deviner. `MentionsRecipient` est partagé avec la sonde. Voir ADR 0008. |
| P5 | `ThreadAddressResolver`, `SdkThreadReplyTransport` (`ctx.ReplyAsync` + `ReplyMode.Thread`, `teams.ReplyAsync` pour les envois différés) |
| P8 | Gestion du clic `Action.Execute` et mise à jour de la carte partagée |

Dépend de : `Contracts`, `Microsoft.Teams.Apps`. N'utilise jamais un autre module (vérifié par `ArchitectureTests`).
