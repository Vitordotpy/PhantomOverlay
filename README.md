# PhantomOverlay

Monitor de hardware, overlay de FPS, benchmarks e ferramentas para o PC, num app só.

> **Download oficial:** apenas em [github.com/Vitordotpy/PhantomOverlay/releases](https://github.com/Vitordotpy/PhantomOverlay/releases).
> O app roda como administrador; não use versões baixadas de outros lugares.
>
> Baseado no [ResetExplode](https://github.com/GustavoReset/ResetExplode) (licença [MIT](LICENSE), aviso de copyright original mantido).

O que mudou em cada versão: [NOVIDADES.md](NOVIDADES.md) (o mesmo texto vai nas notas da release).

## Instalar

| Sistema | Arquivo da release | Observação |
|---|---|---|
| Windows 10/11 (64 bits) | `PhantomOverlay-Setup-win-x64.exe` | Instala em *Arquivos de Programas*, cria atalhos e se atualiza sozinho. |
| Linux (x64) | `PhantomOverlay-Setup-linux-x64` | `chmod +x` e execute. Instala em `~/.local/share/PhantomOverlay`, sem root. **Experimental.** |
| Portátil | `PhantomOverlay-portable-*.zip` / `.tar.gz` | Descompacte e abra. Não se atualiza sozinho (avisa quando há versão nova). |

Confira o arquivo baixado com o `SHA256SUMS.txt` da mesma release.

O instalador aceita `--silent`, `--dir <pasta>`, `--no-desktop`, `--no-launch`, `--uninstall` (com `--purge-data` para apagar também
as configurações) e `--dry-run` (só confere o pacote). `--help` lista tudo.

**Windows:** para temperatura e consumo da CPU é preciso o driver PawnIO (`winget install namazso.PawnIO`); o menu lateral mostra
um botão **CORRIGIR** que instala com um clique. Se o Windows mostrar "O Windows protegeu o computador", clique em
"Mais informações" e "Executar assim mesmo" (o app ainda não tem assinatura digital paga).

## O que tem

**HARDWARE**
- **Sistema**: SO, placa-mãe/BIOS, CPU, RAM por módulo, GPU e discos, com cartões por unidade e relatório exportável (HTML/JSON).
- **Sensores**: todos os sensores em tempo real (LibreHardwareMonitor), com busca e filtros por tipo.
- **Placa de vídeo**: ficha estilo GPU-Z (chip, shaders, memória, PCIe, VBIOS, driver...) e sensores ao vivo; NVML nas NVIDIA.
- **Discos**: resumo da saúde de cada disco.
- **Disk Info**: S.M.A.R.T. completo (SATA, NVMe e pontes USB), com saúde, temperatura e limites, horas ligado, TB lidos/gravados,
  recursos (NCQ, TRIM, cache...), tabela de atributos e alerta de temperatura. Sem administrador, os discos SATA aparecem sem os limites.
- **Disk Mark**: SEQ1M Q8T1, SEQ1M Q1T1, RND4K Q32T16 e RND4K Q1T1 de leitura e escrita, com fila real e sem cache do sistema;
  perfis Padrão, Desempenho NVMe, Real e Pico; MB/s, GB/s, IOPS ou latência; histórico.
- **Uso do espaço**: mapa do que ocupa um disco ou pasta (treemap), com zoom, cores por tipo, filtros e a lista dos maiores itens.
- **Energia** (bateria e fonte) e **Rede** (latência, jitter, perda, velocidade e bufferbloat).

**JOGOS**
- **Biblioteca**: detecta jogos da Steam, Epic, GOG e Ubisoft, com perfil por jogo (prioridade, plano de energia, GPU, argumentos de inicialização).
- **FPS estimado** em jogos populares, **detector de gargalo** ao vivo e por sessão.
- **Overlay** (estilo RTSS): FPS, frametime, 1% low, gráfico e sensores de GPU/VRAM/CPU/RAM/disco, medido por ETW sem injetar nada no jogo.
  Posição livre em qualquer monitor, tamanho fixo ou pela resolução, fundo ajustável, coluna ou faixa horizontal, cores com limites
  de atenção e crítico (rótulos e valores, com código hex), distância da borda e escolha de quando aparece (sempre, fora da área de
  trabalho ou só com jogo aberto). **Perfis de overlay**: um para todos os jogos e um para cada jogo. Atalho **Ctrl+Shift+O**.
- **Soundpad**: toca sons (MP3, WAV, OGG, M4A, FLAC, WMA) junto com a sua voz no Discord e no chat dos jogos, com uma tecla global e um
  volume por som. No Windows precisa de um cabo de áudio virtual, instalado à parte (ex.: [VB-CABLE](https://vb-audio.com/Cable/)); no Linux
  (PipeWire ou PulseAudio) o app cria o microfone virtual sozinho.

**DESEMPENHO**
- **PHANTOM BENCH**: render de CPU (estilo Cinebench), cena de jogo e ray tracing (DXR) na GPU, simulação de jogo, memória e disco.
- **Stress test** de CPU, RAM e GPU com limites de temperatura.
- **Overclock**: limite de energia e teto de clock da GPU NVIDIA e verificação de estabilidade com leitura de erros de hardware.

**FERRAMENTAS** (Windows)
- **Otimização** (memória e ajustes para jogos), **Inicialização** (ativar, desativar e remover programas), **Instalar apps** (winget),
  **Drivers** e **Integração** de iluminação (Corsair iCUE, OpenRGB, Razer Chroma).
- **Papel de parede animado** (Windows e Linux X11): vídeo (MP4, MKV, WebM; decodificado pela placa de vídeo), GIF, APNG e WebP
  animados, imagem com paralaxe ou zoom lento e shaders GLSL, atrás dos ícones da área de trabalho. Um por monitor ou um só por
  todos, limite de FPS, pausa com jogo em tela cheia, janela maximizada, bateria ou tela bloqueada, som opcional (começa mudo) e
  o custo em processador e placa de vídeo na tela. Ao parar, o fundo original volta. Páginas web (HTML) ainda não.

**MAKER** (Windows): portas COM fantasmas e drivers seriais CH340, CP210x, FTDI, Prolific e Arduino.

**Configurações**
- Iniciar com o sistema (abrindo só na bandeja), fechar para a bandeja, tema claro/escuro.
- **Idioma**: português, inglês ou espanhol (ou o do sistema); **temperatura** em °C ou °F.
- **Leituras ao lado da bandeja** (temperatura, uso e consumo de CPU e GPU, VRAM, RAM, FPS): como texto dentro da barra de tarefas
  ("CPU: 56%", "GPU: 61°C") ou como um ícone com o número por item na bandeja, com cor por item e cores de atenção/crítico.
- **Atualizações**: verifica as releases do GitHub ao abrir e a cada 12 h; avisa ou instala sozinho, conferindo o SHA-256.
- Tudo o que você muda fica salvo em `%AppData%\PhantomOverlay` (Windows) ou `~/.config/PhantomOverlay` (Linux).

### Linux
O app e o instalador compilam e rodam no Linux, mas essa versão ainda é **experimental e pouco testada**. Telas que dependem
do Windows (Drivers, Drivers seriais) não aparecem; FPS do overlay, bateria, benchmarks de GPU
e saúde dos discos pelo Windows ficam indisponíveis. O Disk Info usa o `smartctl` (pacote smartmontools) quando instalado.

Ferramentas no Linux, sem root: Inicialização lista o autostart XDG (`~/.config/autostart` e `/etc/xdg/autostart`; um item do
sistema é desligado só para você com uma cópia `Hidden=true` em `~/.config/autostart`) e os serviços `systemctl --user` ligados
por você; Otimização fecha programas pesados (SIGTERM, sem forçar), troca o perfil de energia (`powerprofilesctl`) e mostra
o GameMode e o governor da CPU; Instalar apps usa o Flatpak (`flatpak install --user` do Flathub); Portas COM vira um
diagnóstico de `/dev/ttyUSB*`/`/dev/ttyACM*`, grupo `dialout` e brltty. A Saúde do PC (Visão geral) confere sensores, NVIDIA,
erros do kernel (`journalctl -k`, se o usuário puder ler), perfil de energia, governor e GameMode.

Sensores no Linux, sem root: carga e clock da CPU (`/proc/stat`, cpufreq), temperatura da CPU pelo módulo `coretemp` (Intel)
ou `k10temp` (AMD), memória (`/proc/meminfo`), GPU NVIDIA pela NVML do driver proprietário (`libnvidia-ml.so.1`), GPU AMD
pelo `amdgpu` e as demais leituras do hwmon (placa-mãe, NVMe, SATA). O consumo da CPU (RAPL) só aparece rodando como root.
Se faltar o módulo de temperatura ou o driver da NVIDIA, o aviso no rodapé do menu explica e ajuda a corrigir.

Overlay no Linux (X11, ou XWayland no Wayland): o modo "Só em jogos" detecta o jogo na janela ativa: jogos abertos pela Steam
(inclusive pelo Proton), pelo Lutris ou que estejam na Biblioteca (a Steam do Linux é lida em `~/.steam`, `~/.local/share/Steam`
ou no Flatpak). O overlay fica fora do gerenciador de janelas (por cima de jogos em tela cheia) e os cliques o atravessam.
O FPS não é medido: no Linux não há como ler os quadros de outro processo sem injetar código nele.

## Compilar

Requer o [.NET 10 SDK](https://dotnet.microsoft.com/download).

```
dotnet build PhantomOverlay.slnx
dotnet run --project src/PhantomOverlay.App
```

A versão Debug abre sem pedir administrador (sensores de CPU ficam vazios); a Release pede.

Estrutura:
- `src/PhantomOverlay.Core`: sensores, benchmarks, discos, rede e o resto da lógica, sem interface.
- `src/PhantomOverlay.App`: interface em [Avalonia](https://avaloniaui.net/) (`Views/Pages/*Page.axaml` = uma tela cada), serviços
  (`Services/`: bandeja, atualização, iniciar com o sistema) e o overlay (`Views/OverlayWindow`, `Views/OverlayView`).
- `src/PhantomOverlay.Installer`: instalador (gera `PhantomOverlay-Setup`), com o app compactado dentro.
- Traduções: o texto em português é a chave (`L.T("...")`, `L.F("... {0}", x)` em `src/PhantomOverlay.Core/L.cs`); os dicionários ficam em
  `src/PhantomOverlay.Core/i18n/<área>.en.json` / `.es.json`. Textos das telas `.axaml` são traduzidos sozinhos se estiverem no dicionário.
  `python tools/i18n_check.py` aponta o que falta traduzir.

`PhantomOverlay.exe --screenshot arquivo.png [Tela]` abre o app, vai para a tela e salva uma imagem dela, sem gravar nas configurações
(útil para conferir mudanças de layout). Variáveis: `PHANTOM_SHOT_SCROLL=<px>` rola a tela antes; `PHANTOM_SHOT_OVERLAY=x,y,v|h` liga o overlay
nessa posição (com a janela 100% transparente) e salva também a imagem dele; `PHANTOM_SHOT_FPS=<n>` simula um jogo;
`PHANTOM_SHOT_SETTINGS=<arquivo>` usa outro settings.json (só leitura).

### Gerar os instaladores
- `publicar.bat` (Windows) ou `./publicar.sh` (Linux): publica o app, empacota e gera o instalador e a versão portátil em
  `..\PhantomOverlay-dist\` (ou na pasta de `PHANTOM_DIST`).
- **Release:** crie e envie uma tag (`git tag v0.20.0 && git push origin v0.20.0`) ou rode o workflow *Publicar release* com a versão.
  O GitHub Actions compila Windows e Linux, gera instaladores, versões portáteis e `SHA256SUMS.txt` e publica a release com o
  [NOVIDADES.md](NOVIDADES.md) como notas. A versão vem da tag. Cada push e PR na `main` também é compilado (workflow *Compilar*).

## Base utilizada
- Upscaling: AMD FidelityFX Super Resolution 1 (EASU/RCAS) e NVIDIA Image Scaling, ambos MIT — avisos em `THIRD-PARTY-NOTICES.txt`, que acompanha o app.
- FPS no Linux: [MangoHud](https://github.com/flightlessmango/MangoHud) (MIT), baixado do GitHub pelo botão ATIVAR FPS NESTE JOGO só quando falta no sistema (não vai dentro do app) — aviso em `THIRD-PARTY-NOTICES.txt` e junto da camada baixada.
- Sensores: [LibreHardwareMonitorLib](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (MPL 2.0) — mantenha o aviso de licença ao distribuir.
- Interface: [Avalonia](https://github.com/AvaloniaUI/Avalonia) (MIT) e [Material.Icons.Avalonia](https://github.com/SKProCH/Material.Icons.Avalonia) (MIT).
- Áudio do soundpad: [NAudio](https://github.com/naudio/NAudio), [NLayer](https://github.com/naudio/NLayer) e [NVorbis](https://github.com/NVorbis/NVorbis) (MIT).
- Som do Compartilhar tela: [Concentus](https://github.com/lostromb/concentus) (Opus em C#, BSD de 3 cláusulas) — aviso em `THIRD-PARTY-NOTICES-SHARE.txt`.
- Medição de FPS: [TraceEvent](https://github.com/microsoft/perfview) (MIT), da Microsoft, para ler eventos ETW.
- Direct3D 11/12 e DXC: [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) (MIT).
- Informações do sistema: WMI do Windows; no Linux, `/proc` e `/sys`.

## Licença

MIT — veja o arquivo [LICENSE](LICENSE).
