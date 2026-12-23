# Bourse

**Create by Loris Strange feat Mathéo Mercier**

Plugin Nova-Life : des **points de vente de farm** dont les prix changent **toutes les
15 minutes** (temps réel) en suivant la **vraie bourse** (cours Yahoo Finance : blé, maïs,
café, cuivre, or, pétrole, CAC 40, Bitcoin...).

## Dépendances
- `ModKit.dll` et `AAMenu.dll` installés sur le serveur.
- Le serveur doit pouvoir accéder à `https://query1.finance.yahoo.com` (aucune clé à créer).

## Compilation (Visual Studio)
1. Copier les 7 DLL listées dans `libs/README.md` dans `Bourse/libs/`.
2. Ouvrir **`Bourse.csproj`** et générer en **Release** (ou `dotnet build -c Release`).
3. Copier `bin/Release/net472/Bourse.dll` dans le dossier `Plugins` du serveur.

## Mise en place (staff, en service admin)
Commande **`/bourse`**, ou AAMenu → Administration → Points bleus → **Bourse**.

1. **Produits → Ajouter** : choisir un objet de votre inventaire (ou **Par ID**), le cours
   réel qu'il suit, puis son prix de base.
2. **Nouveau modèle** : donner un nom au point de vente.
3. Choisir le modèle puis **Placer ici** : le point bleu est créé à votre position.

Tous les points de vente partagent les mêmes produits et les mêmes prix.
Pour changer un produit : **Produits → Prix / Cours suivi / Retirer**.

## Utilisation (joueur)
Marcher dans le point bleu → choisir un produit → **Vendre** → saisir la quantité (ou
**Tout vendre**). L'argent est versé en poche.

## Calcul du prix
`prix = prix de base × (100 % + variation réelle du jour × Amplification ± hasard)`

Exemple : blé à +1,5 % en bourse, prix de base 10 € → environ 11,20 € (± 0,20 €).

Les marchés sont fermés la nuit et le week-end : la variation réelle reste alors celle de la
dernière séance, et seule la petite part de hasard fait bouger les prix. Même chose si Yahoo
ne répond pas. L'API Yahoo utilisée n'est pas officielle : elle peut changer un jour.

## Réglages : `Plugins/Bourse/config.json`
Créé au premier démarrage ; redémarrer le serveur après modification.

| Réglage | Défaut | Rôle |
|---|---|---|
| `IntervalleMinutes` | 15 | minutes entre deux changements de prix |
| `Amplification` | 8 | +1 % en bourse = +8 % en jeu |
| `VariationAleatoirePourcent` | 2 | part de hasard, en ± % (0 = que la vraie bourse) |
| `PrixMinPourcent` / `PrixMaxPourcent` | 50 / 200 | limites, en % du prix de base |
