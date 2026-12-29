# Is Freshet ready for the Microsoft Store?

Checked on 29 December 2026 against version 0.6.0 and [Store Policies 7.20](https://learn.microsoft.com/en-us/windows/apps/publish/store-policies). Nothing has been submitted, bought or reserved. This is research, not legal advice.

**Not yet.** If you go ahead, publish an MSIX package, because Microsoft then signs, hosts and updates it for free. The work left is that package, a licence, and a decision on two features. Torrent clients are not banned by name, but policy 11.8 forbids an app that "facilitates" illegal activity, so a reviewer has room to refuse.

## Checklist

### Done here

- [x] Privacy policy written from the code: [PRIVACY.md](../../PRIVACY.md)
- [x] Listing text, search terms and notes for the reviewer: [listing.md](listing.md)
- [x] Routes, signing, licence, NordVPN and export questions looked up, with a recommendation for each

### Only James can do

- [ ] Choose a licence
- [ ] Decide whether the Store version keeps the NordVPN and other VPN sign-ins, and the search plugins
- [ ] Read the privacy policy and say whether "Freshet contributors" and public GitHub issues are right as the name and contact
- [ ] Open a free developer account, which asks for a government ID and a selfie
- [ ] Reserve the name "Freshet" in Partner Center
- [ ] Answer the age rating questions
- [ ] Settle the export questions, with a specialist if in doubt
- [ ] Submit

### Can be built once James decides to go ahead

- [ ] MSIX package, and the changes listed below
- [ ] Full licence texts in THIRD-PARTY-NOTICES.md
- [ ] A link to the privacy policy on the About page
- [ ] Screenshots
- [ ] Signing in GitHub Actions, if the downloads on GitHub should be signed too

## Route: MSIX or the setup file

| | MSIX | Setup .exe |
| --- | --- | --- |
| Signing | Free, by Microsoft | You buy a certificate and sign the setup and every program file in it |
| Hosting and updates | Microsoft | You host each version at an address whose file never changes, and submit every update |
| Code changes | Some, below | Few. Silent install and an offline installer exist already |
| Developer account | [Free](https://learn.microsoft.com/en-us/windows/apps/publish/partner-center/open-a-developer-account) | Free |

Sources: [distribution paths](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/choose-distribution-path), [requirements for setup files](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msi/app-package-requirements).

What MSIX changes for Freshet, from reading the code. None of it has been tried:

- **Installing.** `Installation.cs`, `SetupWindow` and `Freshet.Setup` are not used. Windows installs and removes the app.
- **Starting with Windows, and torrent and magnet links.** The app writes these to the registry. A packaged app's registry writes [go to a private copy](https://learn.microsoft.com/en-us/windows/msix/desktop/desktop-to-uwp-behind-the-scenes), so they have to move to the package manifest.
- **Data.** New files under AppData also go to a private place, and are deleted with the app. Moving from the GitHub version to the Store version, the takeover from WinTorrent, and freeing the Mullvad device on removal all need a test.
- **Search plugins.** They start Python outside the app. Test that it can read the plugin folder.
- **Permission.** The package needs `runFullTrust`, which a [reviewer approves](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/app-capability-declarations). A reason is drafted in the listing.

## Signing

The Store route above needs no certificate. This table matters for the GitHub downloads, or if you choose the setup file.

In the 0.6.0 release, 19 program files have no signature: the setup, `Freshet.exe`, three Freshet libraries, the 11 MonoTorrent libraries, and `Mono.Nat`, `ReusableTasks` and `WinUI.TableView`. The other 647 are signed.

| Option | Cost | Catch |
| --- | --- | --- |
| Microsoft Artifact Signing | About $10 a month | Individuals must be [in the US or Canada](https://learn.microsoft.com/azure/trusted-signing/quickstart). Easiest from GitHub Actions |
| [Certum Open Source](https://shop.certum.eu/open-source-code-signing-on-simplysign.html) | €49 per certificate | Uses a phone app for codes, so harder to automate. For open source, so pick a licence first |
| [SignPath Foundation](https://signpath.org/terms) | Free | Wants an open source licence and no closed parts. Windows App SDK is closed, so ask first |
| Ordinary certificate (OV) | [About $150 to $300 a year](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/code-signing-options), often more | Key must be on a token or in a cloud service |
| EV certificate | $400 a year or more | No longer avoids the SmartScreen warning, so not worth it |

**Recommendation:** none for the Store. For GitHub, Artifact Signing if you live in the US or Canada, otherwise Certum. With any of them, Windows may still warn until the signature has built up a reputation.

## Licence

The repository is public but has no licence, so by default nobody else may copy, change or share the code.

| Licence | Fit |
| --- | --- |
| **MIT (recommended)** | Same as MonoTorrent and nearly every other part. Short, and lets anyone reuse the code, including in closed apps |
| Apache 2.0 | Also fits. Adds a patent grant and asks people to note their changes |
| GPL 3.0 | Keeps copies open, but conflicts with the Windows App SDK terms unless you add an exception. Those terms forbid putting Microsoft's files under a licence that demands their source |
| None | Allowed by the Store. Rules out Certum Open Source and SignPath |

Two gaps to close whichever you pick:

- `THIRD-PARTY-NOTICES.md` has the full licence text for MonoTorrent, Mono.Nat and ReusableTasks only. MIT also asks for the notice of BouncyCastle, WinUI.TableView, the Community Toolkit and .NET.
- The Windows App SDK licence, section 3(b), wants end users to accept terms that protect Microsoft's files. The licence field of the listing does that for the Store, but the GitHub download has nothing.

## NordVPN and the other sign-ins

Freshet trades a Nord access token for a key at `api.nordvpn.com`, which Nord does not document for other apps. Nord's [General Terms](https://my.nordaccount.com/legal/terms-of-service/) of 9 August 2026 forbid "automated means to access our Websites or Services" without written permission, and restrict use of its trademarks. Whether that covers this sign-in is for Nord to say, but it could close a user's account or lead to a complaint to the Store.

**Recommendation:** leave the NordVPN sign-in out of the Store version. Nord customers can use its OpenVPN files, which Freshet supports. Bring it back if Nord agrees in writing.

Mullvad and Private Internet Access have the same question in a milder form. [Mullvad's terms](https://mullvad.net/en/help/terms-service) name its own app, or another WireGuard client with its configuration files. Private Internet Access publishes [scripts for connecting without its app](https://github.com/pia-foss/manual-connections), but its terms were not checked. Ask both, or ship the first Store version with files only.

Message to send, if you want to ask:

> Hello, I make Freshet, a free torrent client for Windows with a built-in WireGuard and OpenVPN tunnel: https://github.com/JamesNMartin/Freshet. A customer of yours can sign in with [an access token / an account number / a user name and password], and the app then uses your API to get a WireGuard key and the server list. I am considering the Microsoft Store. Do you allow this, and may I name your service as one the app works with? If not, I will support your configuration files only.

## Other policy risks

| Policy | Risk | What to do |
| --- | --- | --- |
| 11.8 Illegal activity | A reviewer may see search across torrent sites as facilitating piracy | The listing leaves search out. Safest is a Store version without search plugins |
| 10.2.2 Code added later | Python search plugins are downloaded programs | Same |
| 10.1.1 and 10.1.3 Names | Other products' names in the title or search terms | None are used |
| 10.2.4 Dependencies | Needing a VPN service has to come first in the description | It does |
| 10.2.8 Settings | Starting with Windows and link handling need consent | Both are the user's choice already |
| 10.5.1 Privacy | Desktop apps always need a policy | Drafted |

Other torrent clients are in the Store, for example [X Torrent](https://apps.microsoft.com/detail/9nsr967qlhnb), so the category is possible. That is no promise.

## Export rules for encryption

Freshet contains its own WireGuard and OpenVPN encryption. Microsoft says an app that encrypts for more than things like passwords and signatures [needs an export classification](https://learn.microsoft.com/windows/uwp/security/export-restrictions-on-cryptography), and that this is the developer's job.

What the US rules appear to say:

- Public source code with published encryption is [not subject to the US export rules](https://www.ecfr.gov/current/title-15/subtitle-B/chapter-VII/subchapter-C/part-742/section-742.15), and since 2021 only unpublished methods need a notice by email. The US export office says [the same of a program built from that source](https://www.bis.gov/learn-support/encryption-controls/encryption-items-not-subject-to-ear). WireGuard and OpenVPN are both published, and Freshet's source is public.
- The open point is that the app also contains closed Microsoft parts. That office judges a combined program as a whole.
- The fallback is to classify it yourself as mass market software, 5D992.c. Law firms say [most such software needs no yearly report since 2021](https://www.jonesday.com/en/insights/2021/04/commerce-reduces-requirements-relating-to-massmarket-encryption-items-and-publicly-available-software), but the [export office's own page](https://www.bis.gov/learn-support/encryption-controls/mass-market) still mentions one.

**Next step:** keep the source public, write down 5D992.c as your own classification, and have an export specialist confirm it before the first submission. Your own country may have rules too. France asks the supplier or first importer of encryption software for a [declaration](https://cyber.gouv.fr/reglementation/reglementation-identite-confiance-numerique/controles-reglementaires-cryptographie/controle-moyen-de-cryptologie/), so leave France out of the first release or check its exceptions.

## Reserving the name

In Partner Center choose New product, enter "Freshet" and check availability. For a setup file, the reservation [lapses after three months](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msi/reserve-your-apps-name) if unused, so wait until the package is nearly ready. Whether the name is free could not be checked from here, since only Partner Center shows names that others have reserved. Search for trademarks as well.

An individual account is for work outside your [business, trade or profession](https://learn.microsoft.com/en-us/windows/apps/publish/partner-center/partner-center-developer-account?pivots=store-installer-msix), and cannot be turned into a company account later.
