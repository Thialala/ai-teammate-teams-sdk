# Module Teams

**Rôle :** tout ce qui touche au SDK Teams côté canal : lire l'adresse d'un fil depuis une Activity authentifiée, répondre en L2 sous la racine, publier cartes et clics.

**Ne fait jamais :** laisser le modèle choisir une adresse ; publier au niveau du canal si la racine est absente ; utiliser le « dernier contexte reçu » d'un autre fil.

| Phase | Contenu |
|---|---|
| **P3 (fait)** | `ConnectivityProbe` (réponse fixe à une @mention, dans le fil), `ConnectivityProbePolicy` (décision pure, sans SDK), `ActivityDeduplicator` (rejeu). La sonde est désactivée par défaut et ne lit aucun contenu. Voir ADR 0007. |
| **P4 (fait)** | `InboundMessageReader` : `Activity` → `IncomingMessage`. Il lit le tenant, l'équipe (`team.aadGroupId`, le GUID attendu par Graph), le canal, la racine du fil (`replyChain.id`), l'adresse de service et le type d'expéditeur. S'il manque un élément, il rejette le message avec une raison, sans deviner. `MentionsRecipient` est partagé avec la sonde. Voir ADR 0008. |
| **P5 (fait)** | `InboundMessageReader` tient le rôle de « résolveur d'adresse » prévu : pas de classe `ThreadAddressResolver` en plus. `ThreadReplyAddressCheck` refuse une adresse incomplète ou un `conversation.id` complet. `SdkThreadReplyTransport` envoie les réponses **différées** par `TeamsBotApplication.ReplyAsync` avec le canal, la racine et l'adresse de service **du fil**, une seule fois par clé d'idempotence, sans nouvel essai automatique. Prouvé sur le tenant : réponse sous la bonne racine, vérifiée par Graph. Les réponses dans le tour restent `ctx.ReplyAsync` + `ReplyMode.Thread`. Voir ADR 0009. Depuis P7, le texte part en Markdown étendu, une ligne par paragraphe, ponctuation échappée (`ReplyPayload.ForTeams`, ADR 0011). |
| **P8a (fait), P8b (prouvé sur le tenant)** | `InboundCardActionReader` : clic `Action.Execute` → `CardAction`. Tout vient de l'Activity authentifiée (tenant, équipe, canal, racine par `replyChain.id` ou un `conversation.id` exact, message de la carte, identifiant d'objet Entra du cliqueur) ; de la carte, seuls le verbe exact et l'identifiant opaque de la proposition. Teams n'envoie **pas** `team.aadGroupId` avec un clic (vu en P8b) : l'équipe est alors celle du canal lié, pour un clic venu exactement de ce canal et de ce tenant (`TeamOf`). Un clic rejeté est journalisé avec sa forme, sans valeur (`ShapeOf`). `SdkThreadReplyTransport` envoie une carte (`ToMessage` : une pièce jointe Adaptive Card avec exactement notre JSON) et la **remplace** pour tout le monde (`UpdateAsync` → `UpdateActivityAsync`, canal et adresse de service du fil, adresse vérifiée ; prouvé en P8b). Voir ADR 0012. |

Dépend de : `Contracts`, `Microsoft.Teams.Apps`. N'utilise jamais un autre module (vérifié par `ArchitectureTests`).
