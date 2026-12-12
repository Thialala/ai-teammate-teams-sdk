# ADR 0004 — Identités et identifiants

**Statut :** accepté (P1) pour la stratégie ; les vérifications réelles se font en P3–P8.

## Les identités sont distinctes
Aucune ne doit être supposée présente ou autorisée parce qu'une autre l'est.

| Identité | Rôle | Mécanisme prévu | Preuve attendue |
|---|---|---|---|
| Opérateur (vous) | Teams CLI : création et package de l'application | `teams login` (flux supporté, jamais de mot de passe dans le chat) | Tenant Teams vérifié avant toute modification |
| Bot / application Entra `PlanSync Ignite` | Connexion Socket Mode, envoi des réponses, jeton Graph **application** pour les messages RSC | Identifiants propres du bot (secret en local, `AzureAd:*`) | Jeton accepté par Teams ; lecture Graph limitée à l'équipe consentie |
| Inférence Azure (Foundry) | Appel du modèle | Entra ID via `AzureCliCredential` après `az login --use-device-code` fait **par vous** | Rôle d'inférence présent ; sinon blocage signalé, aucun élargissement automatique |
| Accès au fichier Word | Lecture, puis écriture si démontrée | `Files.SelectedOperations.Selected` + attribution explicite sur le seul fichier | Fichier voisin refusé ; voir ADR 0005 |
| Approbateur | Clic `Approve` | Activité authentifiée dont l'identifiant d'objet Entra figure dans `PlanBinding` | Un message, une réaction ou un nom affiché n'autorise jamais rien |

## Secrets en local
- Le chemin « sans secret » (`--no-secret`, identité managée ou fédérée) n'existe que pour une identité **hébergée dans Azure**. Il sera documenté mais **ne peut pas être démontré sur le poste local** ; on ne prétendra pas le contraire.
- Pour le pilote local : le secret du bot est stocké avec **`dotnet user-secrets`** (profil utilisateur Windows, **hors du workspace et de git**). L'hôte le lit grâce à `UserSecretsId` ; clés attendues : `AzureAd:TenantId`, `AzureAd:ClientId`, `AzureAd:Instance`, `AzureAd:ClientCredentials:0:SourceType` (`ClientSecret`) et `AzureAd:ClientCredentials:0:ClientSecret`. **Aucune valeur n'est écrite dans ce dépôt.**
- À la création de l'inscription (P3, après votre approbation) : la sortie JSON de la CLI est capturée en mémoire, seul l'identifiant d'application est affiché ; le secret va directement dans `user-secrets`. La CLI n'est jamais lancée avec une option qui écrit le secret dans un fichier du workspace.
- Jamais de jeton, de secret ou de contenu de message dans les journaux, traces ou exceptions. Les journaux de socket ne contiennent que région et statut.

## À vérifier (non démontré à ce stade)
- Que `teams app create --json` ne renvoie pas le secret sur la sortie standard d'une manière qui empêche cette capture (sinon : arrêt et question avant exécution).
- Que le jeton Graph obtenu avec les identifiants du bot porte bien le droit RSC consenti (`webApplicationInfo.id` = identifiant du bot).
- Les rôles Azure nécessaires à l'inférence sur le projet Foundry choisi.
