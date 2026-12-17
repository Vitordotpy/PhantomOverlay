# Assinatura digital (Windows) com a SignPath Foundation

Objetivo: o instalador, o app e a versão portátil saírem assinados, para o Windows (SmartScreen, controle de conta de
usuário e antivírus) mostrar um editor conhecido em vez de "Editor desconhecido". A SignPath Foundation assina de graça
projetos open source; o certificado sai em nome da **SignPath Foundation** (é ela que aparece como editora).

A assinatura já está pronta no `.github/workflows/publicar.yml`, **desligada**: só roda quando a variável do repositório
`SIGNPATH_ORGANIZATION_ID` existir. Sem ela, a release sai sem assinatura, como hoje.

## 1. Antes de pedir

- [ ] **Autenticação em dois fatores (MFA)** ligada no GitHub (obrigatória para todos da equipe, no GitHub e na SignPath).
- [ ] **Drivers do Maker (ponto de atenção).** As regras da SignPath pedem que o projeto não tenha componentes proprietários
      ("System Libraries" são exceção). O `PhantomOverlay.Core.dll` embute os drivers oficiais CH340 (WCH), CP210x
      (Silicon Labs) e FTDI, que são proprietários, sem modificação e com a assinatura WHQL dos fabricantes
      (`src/PhantomOverlay.Core/Drivers`). Caminhos:
      - perguntar à SignPath no pedido (texto abaixo já explica), ou
      - trocar por download do site oficial do fabricante na hora de instalar, conferindo o SHA-256 (o app deixa de
        carregar arquivos proprietários).
- [ ] Seção **"Code signing policy"** e **privacidade** no README (texto pronto na seção 4). Pode entrar já no pedido
      ou logo depois da aprovação.

## 2. Pedido

Página: <https://signpath.org/apply> (o formulário só carrega no navegador). Respostas sugeridas, em inglês:

- **Project name:** PhantomOverlay
- **Repository:** https://github.com/Vitordotpy/PhantomOverlay
- **Homepage / download page:** https://vitordotpy.github.io (downloads: https://github.com/Vitordotpy/PhantomOverlay/releases)
- **License:** MIT (OSI approved), all project code. Third-party libraries come from NuGet under their own OSS licenses
  (Avalonia MIT, LibreHardwareMonitorLib MPL-2.0, SkiaSharp MIT, etc.).
- **Description:**
  > PhantomOverlay is a free, open-source PC hardware monitor and game toolkit for Windows and Linux: in-game FPS overlay
  > (ETW, no injection), sensors, GPU/CPU/disk benchmarks, disk health (S.M.A.R.T.), disk space map, game library with
  > per-game profiles, network test, driver and startup tools. It is a fork of ResetExplode (MIT), rewritten on .NET 10
  > and Avalonia. Releases are built from source by GitHub Actions on GitHub-hosted runners (`.github/workflows/publicar.yml`)
  > and published on GitHub Releases with SHA-256 checksums.
- **What will be signed:** the Windows app (`PhantomOverlay.exe`, `PhantomOverlay.dll`, `PhantomOverlay.Core.dll`) and the
  installer (`PhantomOverlay-Setup-win-x64.exe`, a single-file .NET app that installs to Program Files, creates shortcuts,
  registers in "Installed apps" and has a clean uninstaller). Product name "PhantomOverlay" and the same version in all files.
- **Admin rights / system changes:** the app runs elevated because hardware sensors and ETW frame timing need it. Nothing is
  changed silently: every system change is a button the user clicks, explained on screen. Permanent changes (Windows tweaks,
  startup entries, driver installs) ask for confirmation and can be undone/restored; the GPU power and clock limits
  (official NVIDIA NVML API) are temporary, reset on reboot and have a "restore defaults" button.
- **Network / privacy:** no telemetry. Network access only for: update check on GitHub (can be turned off), driver lookup
  on NVIDIA/AMD when the user opens the Drivers page, speed test on speed.cloudflare.com when the user runs it, HowManyFPS
  only with the user's own API key, Corsair SDK download from GitHub when the user asks for it.
- **Third-party drivers (question):**
  > The "Maker" page can install official USB-serial drivers (WCH CH340, Silicon Labs CP210x, FTDI) for Arduino-style boards.
  > They are bundled unmodified as embedded resources, keep the vendors' WHQL signatures and are not signed by us.
  > If bundling them conflicts with the "no proprietary components" rule, we will switch to downloading them from the
  > vendors' sites at install time. Please let us know which you prefer.
- **Team:** Vitordotpy, author, reviewer and approver (single maintainer).

## 3. Depois da aprovação (no site da SignPath)

1. **Projeto** ligado ao repositório `https://github.com/Vitordotpy/PhantomOverlay` (slug sugerido: `PhantomOverlay`).
2. **Política de assinatura** de release (slug sugerido: `release-signing`), com aprovação manual. As releases são geradas
   a partir de **tags** `vX.Y.Z` (a verificação de origem fala de branches: confirme com eles que tags são aceitas, ou
   libere `main` e a gente passa a publicar pelo "Run workflow" na `main`).
3. **Duas configurações de artefato** (slugs `app` e `setup`). O app é assinado antes de entrar no instalador, e o
   instalador depois, por isso são dois pedidos por release (você aprova os dois).

   `app`:
   ```xml
   <artifact-configuration xmlns="http://signpath.io/artifact-configuration/v1">
     <zip-file>
       <pe-file path="PhantomOverlay.exe"><authenticode-sign/></pe-file>
       <pe-file path="PhantomOverlay.dll"><authenticode-sign/></pe-file>
       <pe-file path="PhantomOverlay.Core.dll"><authenticode-sign/></pe-file>
     </zip-file>
   </artifact-configuration>
   ```

   `setup`:
   ```xml
   <artifact-configuration xmlns="http://signpath.io/artifact-configuration/v1">
     <zip-file>
       <pe-file path="PhantomOverlay-Setup.exe"><authenticode-sign/></pe-file>
     </zip-file>
   </artifact-configuration>
   ```
4. **Token de API** de um usuário com permissão de "submitter".

## 4. Ligar no GitHub

Em *Settings › Secrets and variables › Actions* do repositório:

| Tipo | Nome | Valor |
|---|---|---|
| Secret | `SIGNPATH_API_TOKEN` | token de API da SignPath |
| Variable | `SIGNPATH_ORGANIZATION_ID` | ID da organização na SignPath (liga a assinatura) |
| Variable | `SIGNPATH_PROJECT_SLUG` | opcional; padrão `PhantomOverlay` |
| Variable | `SIGNPATH_POLICY_SLUG` | opcional; padrão `release-signing` |

Na próxima release, o job do Windows para em "Assinar o app" e "Assinar o instalador" até você aprovar cada pedido no
site da SignPath (espera até 1 h por pedido). Depois confere se a assinatura ficou válida; se não ficou, a release falha
em vez de sair sem assinatura.

### Texto para o README (exigido pela SignPath)

```markdown
## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- Committers and reviewers: [Vitordotpy](https://github.com/Vitordotpy)
- Approvers: [Vitordotpy](https://github.com/Vitordotpy)

Only the Windows files built by GitHub Actions from this repository are signed (`PhantomOverlay.exe`, `PhantomOverlay.dll`,
`PhantomOverlay.Core.dll` and `PhantomOverlay-Setup-win-x64.exe`). Bundled third-party drivers keep their vendors' signatures.

## Privacy policy

This program will not transfer any information to other networked systems unless specifically requested by the user or
the person installing or operating it. The only automatic request is the update check on GitHub (api.github.com), which
can be turned off in Settings. Everything else (driver lookup on NVIDIA/AMD, speed test on speed.cloudflare.com, HowManyFPS
with your own key, Corsair SDK download) only happens when you use that feature.
```
