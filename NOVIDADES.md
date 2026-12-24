## Novidades da v0.32.0

**Papel de parede animado (grátis)**
- Nova tela Ferramentas > Papel de parede: vídeo (MP4, MOV, MKV, WebM), GIF/APNG/WebP animado, imagem com paralaxe pelo
  mouse ou zoom lento, e shader GLSL, no fundo da área de trabalho, atrás dos ícones (Windows e Linux X11).
- Biblioteca com miniaturas (dá para arrastar arquivos) e três exemplos próprios: Aurora, Gradiente vivo e Montanhas.
- Um papel por monitor ou um só esticado por todos; preencher, caber ou esticar; limite de FPS.
- Gasta pouco: vídeo decodificado pela placa de vídeo (NVDEC, VAAPI, D3D11) e pausa sozinho com jogo em tela cheia, janela
  maximizada, na bateria ou com a tela bloqueada. A tela mostra quanto ele gasta de CPU e GPU.
- Som do vídeo opcional (vem mudo), com volume.
- Ao desligar ou fechar o app, o fundo original volta; o papel de parede do sistema nunca é alterado.

## Novidades da v0.31.0

**Compartilhar tela pela internet**
- A transmissão agora aparece dentro do app: quem assiste tem tela cheia (F11), estatísticas (S), sensores (O), mudo (M)
  e a lista de quem está assistindo; quem hospeda vê a prévia ao vivo, quem está na sala (com EXPULSAR) e os números.
- Convite pela internet sem servidor próprio: COPIAR LINK gera um link `phantomoverlay://` que abre o app e entra na sala.
  A conexão é combinada por relays públicos (Nostr), com tudo cifrado pela chave da sala.
- O roteador abre a porta sozinho (UPnP/NAT-PMP) quando dá, e o app avisa quando a internet está atrás de CGNAT.
- Troca manual de códigos (PO-PEDIDO / PO-RESPOSTA) para quando os relays não acharem a sala.
- Quem não consegue conectar direto assiste repassado por outro espectador, ainda com criptografia de ponta a ponta.
- Campo "Meu servidor TURN" em Configurações para redes que nada mais atravessa.
- Som do sistema (Opus) com volume e mudo; sensores do PC de quem hospeda por cima do vídeo.
- Qualidade automática: a taxa e a resolução caem quando a rede de alguém piora e voltam quando melhora.
- Correções: botão ATUALIZAR não sai mais do cartão; endereços do Docker e de máquinas virtuais não aparecem mais.

## Novidades da v0.30.0

**Compartilhar tela (rede local)**
- Nova página Ferramentas > Compartilhar tela: mostre a tela inteira ou só a janela do jogo para quem tem o PhantomOverlay
  na mesma rede, sem servidor e com criptografia de ponta a ponta.
- Quem hospeda escolhe a qualidade (720p/1080p/original, 30/60 FPS, taxa), vê quem está assistindo e pode expulsar.
- Quem assiste vê as salas da rede sozinhas e entra com a chave; janela com tela cheia (F11) e estatísticas (S).
- Vídeo H.264 pela placa de vídeo (NVIDIA NVENC; VAAPI no Linux; AMF e Media Foundation no Windows) ou OpenH264.
- Pacotes perdidos são reenviados e a imagem se recupera sozinha, sem ficar travada.
- Por enquanto só na mesma rede (ou rede virtual). Convite pela internet vem na próxima fase.

**Logs**
- Nova tela Logs: o que o app registrou (erros, avisos e conexões do compartilhamento), com COPIAR TUDO, SALVAR e ABRIR
  PASTA. No Compartilhar tela, o botão COPIAR LOG. A chave da sala nunca entra no log.

## Novidades da v0.29.0

**Soundpad**
- Nova tela em JOGOS: adicione sons (MP3, WAV, OGG, M4A, FLAC, WMA, até 10 minutos) e dê uma tecla global a cada um. O som
  sai junto com a sua voz no microfone que você escolher no Discord ou no jogo.
- Volume por som e volumes separados para a sua voz, para o que os outros ouvem e para o que você ouve no fone. Prévia só no fone,
  um som por vez, tecla para parar todos.
- **Windows:** precisa de um cabo de áudio virtual, instalado à parte, como o VB-CABLE; a tela mostra o passo a passo e acha o cabo sozinha.
- **Linux (experimental):** o app cria o microfone virtual "PhantomOverlay-Mic" pelo PipeWire ou PulseAudio, sem driver.
- A sua voz só passa pela memória do PC: não é gravada nem enviada.

## Novidades da v0.28.1

**Escolha do disco**
- Overlay: em "O que mostrar", **Disco mostrado** escolhe "Todos (o mais ocupado)" ou um disco (C:, D:..., com o modelo ao lado).
  Vale por perfil: o perfil de um jogo pode olhar o SSD onde ele está instalado.
- Barra de tarefas: **Disco das leituras de disco** em Configurações.
- A letra do disco aparece junto: "DISCO E:" com um disco escolhido; com "Todos", a letra do mais ocupado no uso ("C: 12%").
  Leitura e escrita com "Todos" continuam sendo a soma dos discos.

## Novidades da v0.28

**Uso dos discos no overlay e na barra de tarefas**
- Novo grupo **Disco** no overlay: tempo ativo (o "%" do Gerenciador de Tarefas, do disco mais ocupado) e leitura/escrita
  em MB/s somando todos os discos. Com limites de atenção e crítico e cor própria, como os outros itens.
- Nas leituras da barra de tarefas (texto ou ícones): uso do disco, leitura e escrita.
- Funciona sem administrador (contadores de desempenho do Windows; no Linux, /proc/diskstats).

## Novidades da v0.27.1

**Linux: o FPS automático não trava mais launchers**
- O botão ATIVAR FPS NESTE JOGO ligava a opção "MangoHud" do Heroic, que injeta o MangoHud também no launcher do jogo:
  o do Black Desert ficava preso no ícone de carregamento. Agora o app liga só a camada Vulkan do MangoHud (MANGOHUD=1),
  no Heroic e na Steam, e desfaz o que a v0.27.0 tinha ligado ao clicar de novo.
- O MangoHud não entra em launchers e auxiliares conhecidos (Black Desert, Ubisoft, Rockstar, Battle.net, GOG, EA, Riot).
- Jogos nativos de Linux em OpenGL deixam de mostrar o FPS; jogos pelo Proton (DirectX → Vulkan) continuam.

## Novidades da v0.27.0

**Linux: FPS automático com um botão**
- Novo cartão "FPS no Linux" na tela Overlay: o botão ATIVAR FPS NESTE JOGO instala e configura o MangoHud sozinho,
  sem senha. Lançadores em Flatpak (Heroic, Steam) ganham a extensão do Flathub; jogos nativos usam o MangoHud oficial,
  baixado com verificação do arquivo e instalado só para o seu usuário.
- A configuração vai por arquivo (~/.config/MangoHud/MangoHud.conf, sem apagar o que já estava lá) e o MangoHud é ligado
  no lançador certo: opções de inicialização da Steam ou configuração do jogo no Heroic. Depois, só reabrir o jogo.
- O HUD do próprio MangoHud fica invisível por padrão, para aparecer só o overlay do PhantomOverlay (opção para mostrar).
- Quando um jogo fica sem FPS, um aviso oferece ativar (uma vez por jogo). As instruções manuais foram para "Avançado".

## Novidades da v0.26.1

**Linux: jogos do Heroic, Lutris e Bottles**
- Jogos abertos por lançadores em Flatpak (como o Heroic) agora são reconhecidos pelo processo certo: o overlay lê o FPS
  do MangoHud e o perfil por jogo funciona. Antes o app pegava o número do processo de dentro da caixa do Flatpak.
- Jogos do umu (Heroic, Lutris) não ficam mais todos com o mesmo perfil, e janelas internas do Wine não contam como jogo.
- A tela Overlay explica como ligar o MangoHud no Heroic (variável MANGOHUD_CONFIG, com botão para copiar).

## Novidades da v0.26

**Upscaling (tela nova em JOGOS)**
- Motor próprio por captura: o jogo roda em janela/sem borda numa resolução menor e o PhantomOverlay amplia para a tela
  inteira com FSR 1, NIS ou bilinear, numa janela por cima que deixa os cliques passarem. Atalho Ctrl+Shift+U, perfil por
  jogo e medições (FPS capturado e exibido, custo na GPU, latência) na tela e no overlay.
- Geração de quadros 2x (EXPERIMENTAL, desligada por padrão): cria um quadro intermediário entre dois reais. Sem os vetores
  de movimento do jogo, HUD e bordas de objetos rápidos podem tremer; acrescenta cerca de um quadro de latência. Limite o
  FPS do jogo à metade da taxa do monitor.
- Linux (X11/XWayland): medido numa RTX 3050 de 960x540 para 1920x1080: FSR 0,4 ms, NIS 0,7 ms, geração de quadros
  70 → 140 FPS com 1,5 ms de GPU.
- Windows: o mesmo motor com Windows.Graphics.Capture e Direct3D 11. EXPERIMENTAL: ainda não foi testado num Windows real;
  se der problema, desligue e nos conte.
- Linux: upscaling pelo gamescope por jogo na Biblioteca (resolução interna, FSR/NIS, nitidez, limite de FPS), aplicado nas
  opções de inicialização da Steam preservando as que já existem (ex.: MangoHud), ou no JOGAR de jogos fora da Steam.

## Novidades da v0.25

**Linux: overlay**
- Atalho Ctrl+Shift+O liga e desliga o overlay (X11). Se outro programa já usa a tecla, o app avisa.
- O overlay acompanha o monitor do jogo.
- FPS no Linux pelo MangoHud (0.7 ou mais novo): a tela Overlay mostra a linha para pôr nas opções de inicialização do
  jogo na Steam, com botão para copiar.
- Aviso de pendrive e dispositivo USB conectado, como no Windows.

**Linux: ferramentas liberadas**
- Inicialização: programas que abrem com o sistema (pastas de autostart) e serviços do usuário, com ligar/desligar.
- Otimização: fechar programas pesados, perfil de energia, GameMode e governor da CPU.
- Instalar apps pelo Flathub (Steam, Chrome, Discord, VLC).
- Portas COM: diagnóstico de portas seriais, grupo dialout e brltty.
- Visão geral → Saúde do PC com itens do Linux: sensores, NVIDIA, erros do kernel, perfil de energia (o modo economia
  causa travadas em jogos), governor e GameMode.

**Disk Mark no Linux**
- Agora mede o disco de verdade, sem o cache do sistema (antes um SSD SATA chegava a mostrar 3300 MB/s de leitura).

## Novidades da v0.24

**Overlay**
- O horário (e o nome do jogo) no rodapé do overlay agora tem o mesmo tamanho dos outros rótulos.

**Linux: telas que estavam vazias**
- Sistema: sistema operacional, placa-mãe e BIOS, processador (P-cores e E-cores, caches), memória, placa de vídeo e
  discos com dados reais, também no relatório exportado. Os cartões de unidades mostram só os discos de verdade, com
  o modelo, e as partições NTFS voltaram a aparecer (também no Uso do espaço).
- Energia: bateria de notebook (carga, desgaste, ciclos, consumo) e o perfil de energia ativo.
- Discos: saúde resumida de cada disco pelo smartctl. Sem root, o botão "Ler como administrador" lê todos os discos
  pedindo a senha uma vez só (também no Disk Info).

**Linux: correções**
- Benchmark de Disco e "Memória e carregamento" não falham mais (na raiz ou com /tmp na memória) e agora medem o disco de
  verdade, sem o cache do sistema.
- A chave da API HowManyFps é salva (em arquivo só seu, com permissão 600).
- O OpenRGB é encontrado também no Flatpak e no PATH; a Razer avisa que o Synapse é só do Windows.
- Escolher o executável de um jogo aceita programas do Linux, não só .exe; "fechar a Steam" funciona no Linux.
- Guia de overclock pela placa-mãe e versão do driver da GPU no Linux.
- Textos que citavam o Windows em telas que funcionam nos dois sistemas.

## Novidades da v0.23

**Linux: overlay em jogos**
- O modo "Só em jogos" agora funciona no Linux: o overlay aparece com um jogo em primeiro plano, aberto pela Steam
  (inclusive pelo Proton), pelo Lutris ou que esteja na Biblioteca, e some ao sair dele. Os perfis por jogo também valem.
- O overlay fica por cima de jogos em tela cheia, os cliques o atravessam e ele não aparece no Alt+Tab (X11/XWayland).
- "Some na área de trabalho" também funciona no Linux.
- O FPS continua só no Windows: no Linux o overlay mostra o jogo e os sensores, sem FPS.
- A Biblioteca encontra os jogos da Steam do Linux (antes ficava vazia).
- JOGAR no Linux: o perfil "Alto desempenho" usa o perfil "performance" do sistema (powerprofilesctl) em vez de falhar,
  jogos adicionados à mão abrem, e o processo do jogo (inclusive pelo Proton) é encontrado.
- "RAM usada" no overlay e o tamanho do teste de stress de RAM agora funcionam no Linux.

**Overlay**
- "Mostrar overlay" é lembrado entre aberturas. Antes começava desligado toda vez, então com o app iniciando só na
  bandeja o overlay não aparecia até você abrir o app e ligá-lo.

## Novidades da v0.22.1

**Iniciar com o sistema**
- Com "Ao iniciar com o sistema, abrir só na bandeja" ligado, o app agora abre só na bandeja, sem mostrar a janela
  (Windows e Linux). Antes a janela abria mesmo com a opção ligada.

## Novidades da v0.22

**Linux: sensores de verdade**
- Corrigido: na v0.21.1 o app fechava ao abrir no Linux (faltava uma DLL no pacote).
- Temperatura, uso e clock da CPU (por núcleo, com P-cores e E-cores), memória, GPU NVIDIA (pelo driver proprietário) e
  GPU AMD, além de placa-mãe, NVMe e SATA. Tudo sem precisar de root; barra lateral, overlay, Visão geral, Sensores,
  Gargalo e Placa de vídeo passam a mostrar os valores.
- Se faltar algo, o rodapé do menu avisa: módulo de temperatura da CPU (coretemp/k10temp, o app carrega para você) ou
  driver proprietário da NVIDIA (abre "Drivers adicionais").

**Linux: leituras no painel com rótulo**
- Novo modo **texto no painel**: "CPU: 56%   GPU: 61°C" ao lado do ícone do PhantomOverlay, como a faixa da barra de
  tarefas no Windows (GNOME/Zorin/Ubuntu, KDE e XFCE). Clique para abrir o app. O modo com um ícone por item continua
  disponível em Configurações.

## Novidades da v0.21.1

**Correções para telas com escala acima de 100%** (ex.: monitor 2K a 125%)
- Uso do espaço: os nomes das pastas e arquivos no mapa saíam fora do lugar e ficavam cortados nas faixas de título.
- Leituras na barra de tarefas: o texto agora é desenhado direto no tamanho em pixels da tela, sem o mesmo risco.

## Novidades da v0.21

**Perfis de overlay por jogo**
- Crie perfis de overlay (posição, tamanho, fontes, cores, limites e itens) e escolha um para **todos os jogos** e outro para
  **cada jogo**. Fora de jogos vale o perfil Padrão.
- O jogo é reconhecido pela pasta de instalação (Steam, Epic, GOG, Ubisoft e os adicionados na Biblioteca). Jogos fora da
  biblioteca também aparecem na lista enquanto estão abertos.
- Suas configurações de overlay viram o perfil Padrão sozinhas na primeira abertura.

**Cores**
- Cor própria para cada rótulo: FPS, 1% low, GPU, VRAM, CPU, RAM e nome do jogo.
- Toda cor mostra o código hex (#RRGGBB) com botão de copiar; dá para colar um código para usar a mesma cor.

**Overlay**
- **Distância da borda** ajustável: em 0 o overlay encosta no canto da tela.
- Em faixa horizontal, o 1% low fica ao lado do FPS (a faixa fica mais baixa).
- O fundo escuro acompanha só o texto: não sobra mais espaço vazio à direita.

## Novidades da v0.20

**Idiomas**
- O app inteiro (e o instalador) agora em **português, inglês e espanhol**. Escolha em Configurações › Idioma e unidades;
  "Automático" segue o idioma do sistema. Números no formato do idioma escolhido.

**Leituras na barra de tarefas**
- Novo modo **texto na barra de tarefas** (Windows): "CPU: 56%", "GPU: 61°C", "RAM: 69%"... direto na barra, à esquerda da seta ^,
  com a cor do texto acompanhando a barra (clara ou escura) e mudando para atenção/crítico pelos limites do overlay.
  Some junto com a barra em jogos de tela cheia; clique para abrir o app.
- O modo de ícones na bandeja continua disponível e agora já fica fixado na barra, fora da seta ^ (Windows 11).

**Temperatura em °C ou °F**
- Escolha a unidade em Configurações; vale para todas as telas, overlay, barra de tarefas e relatório.
  Limites digitados (stress test, overlay, alerta de disco) aparecem na unidade escolhida.

**Overlay**
- Tamanho da fonte ajustável: **fonte do texto** (8 a 32 pt) e **fonte do FPS** (10 a 72 pt), separadas.

## Novidades da v0.19

**Agora é PhantomOverlay**
- Novo nome, novo ícone e app reescrito sobre .NET 10 e Avalonia, base para a versão de Linux.
  Configurações e históricos da versão anterior são trazidos automaticamente na primeira abertura.

**Instalador e atualização automática**
- Instalador próprio para Windows (`PhantomOverlay-Setup-win-x64.exe`) e Linux (`PhantomOverlay-Setup-linux-x64`):
  atalhos no menu, entrada em "Aplicativos instalados" e desinstalação limpa (apagar as configurações é opcional).
- O app procura versões novas nas releases do GitHub ao abrir e a cada 12 h. Avisa ou, se você preferir, baixa,
  confere o SHA-256 e atualiza sozinho, mantendo as configurações. Também há a versão portátil em .zip / .tar.gz.

**Configurações (nova tela)**
- Iniciar junto com o sistema (no Windows por tarefa agendada, porque o app precisa de administrador), abrindo só na bandeja.
- Fechar a janela minimiza para a bandeja; "Sair" fica no menu do ícone.
- Leituras fixas na bandeja, ao lado do relógio: temperatura, uso e consumo de CPU e GPU, VRAM, RAM e FPS,
  um ícone com o número para cada item, com cor escolhida por item.
- Tudo fica salvo: posição e tamanho da janela, última tela aberta, categorias abertas e o estado das opções de cada tela.

**Overlay**
- Posição livre: arraste numa miniatura do monitor, use os atalhos de canto e centro ou arraste o próprio overlay na tela.
  A posição é proporcional e vale em qualquer resolução. Monitor fixo ou o do jogo.
- Tamanho de 50% a 250%, com opção de acompanhar a resolução (100% em 1080p, 133% em 1440p, 200% em 4K);
  fundo com transparência ajustável; disposição em coluna ou faixa horizontal.
- Cores: rótulos e valores à sua escolha e limites de atenção e crítico por item (temperatura, uso, FPS, frametime...).
- Quando aparece: sempre, fora da área de trabalho ou só com jogo aberto. Pré-visualização ao vivo na própria tela.

**Discos**
- **Disk Info**: S.M.A.R.T. completo de cada disco (SATA, NVMe e USB), com saúde, temperatura, horas ligado, dados lidos
  e gravados, recursos, tabela de atributos e alerta de temperatura.
- **Disk Mark**: SEQ1M Q8T1, SEQ1M Q1T1, RND4K Q32T16 e RND4K Q1T1 de leitura e escrita, com fila real e sem cache,
  perfis, várias passadas e histórico.
- **Uso do espaço**: mapa do que ocupa o disco, com zoom por pasta, cores por tipo de arquivo, filtros e a lista dos maiores itens.

## Novidades da v0.17

**Correções e melhorias pedidas pela comunidade**
- **Clock da CPU (#13):** a Visão Geral, o overlay e o PHANTOM BENCH agora mostram o clock dos núcleos que estão trabalhando
  (carga a partir de 10%), como o Gerenciador de Tarefas, em vez da média de todos os núcleos, que caía por causa dos parados.
- **Stress test (#7):** o registro agora é redimensionável (arraste a divisória entre o gráfico e o registro) e mostra CPU, GPU e RAM da máquina.
- **Sistema (#7):** a data de instalação do Windows aparece em Sistema operacional, e Placa-mãe e BIOS ganhou o bloco
  "Computador / notebook" com fabricante, modelo, família e SKU (útil em notebooks Acer Nitro e outros que só trazem um código na placa-mãe).
- **Discos (#7):** novo teste de **setores defeituosos**, só leitura (modo rápido de 10% ou completo), com cancelamento.
- **Janela maximizada (#7):** não fica mais atrás da barra de tarefas, em qualquer lado da tela.
- **Segurança (#5):** `SECURITY.md` com canal privado para relatar vulnerabilidades, e `SHA256SUMS.txt` em cada release.
- **Windows 32 bits (#6):** as releases trazem também `PhantomOverlay-x86.exe` (experimental: sensores de CPU, ray tracing e
  iluminação Corsair podem não estar disponíveis em 32 bits).

## Novidades da v0.16

**Nova página · FERRAMENTAS › Inicialização**
- Lista os programas que abrem junto com o Windows: chaves Run do registro (usuário, todos os usuários, 32 e 64 bits)
  e pastas Inicializar, com descrição, fabricante e aviso quando o arquivo do programa não existe mais.
- Interruptor para ativar/desativar, igual ao Gerenciador de Tarefas: a entrada continua lá e pode ser religada.
- Botão **REMOVER** com confirmação; o programa continua instalado e tudo pode ser desfeito em **Restaurar removidos**.

**Nova página · FERRAMENTAS › Instalar apps**
- Os essenciais depois de formatar o PC: Steam, Google Chrome, Discord, Lightshot, 7-Zip, WinRAR e VLC.
- Instala pelo winget (instalador de pacotes da Microsoft que já vem no Windows): versão oficial mais recente,
  sem janelas, um app de cada vez, com o resultado de cada um na lista.
- Mostra o que já está instalado; se o winget ainda não existir (PC recém-formatado), um botão abre a Microsoft Store
  para atualizar o "Instalador de Aplicativo".

**Nova categoria · MAKER** (Arduino, ESP32 e conversores USB-serial)
- **Portas COM**: a limpeza de dispositivos fantasmas e de números COM presos saiu de Otimização e ganhou página própria.
- **Drivers seriais**: diagnóstico das placas com CH340/CH341, CP2102/CP210x, FTDI, Prolific PL2303 e Arduino
  (sem driver, código 10, código 43, FTDI falsificado travado em PID 0000), com a orientação de cada caso.
- **REINSTALAR** remove o dispositivo e faz o Windows detectar de novo com o melhor driver.
- Lista as versões de driver guardadas no Windows para cada chip, com **REMOVER** (backup antes): volta para uma versão
  anterior quando a nova não funciona com clones, ou desinstala de vez. **Restaurar removidos** desfaz.
- **Drivers incluídos no app**: CH340 4.0, CP210x 11.6, FTDI 2.12.36.20 e Arduino, oficiais e assinados, instalam sem internet
  (ideal logo depois de formatar), com a placa conectada ou não. Também abre a página oficial de cada fabricante.
- **Arduino IDE**: instalar/atualizar pelo winget, fechar programas que prendem a porta COM e limpar o cache de índices
  quando a IDE trava em "Downloading index".

**Novo benchmark · Ray tracing (GPU)**
- Teste em Direct3D 12 com DXR 1.1 que usa os núcleos de ray tracing (RTX 20+, Radeon RX 6000+, Intel Arc): 4 mil objetos,
  reflexos de reflexos, sombras suaves, oclusão de ambiente e iluminação indireta, com a cena refeita a cada frame.
- Feito para comparar com confiança: aquecimento sem medir, 3 passadas iguais, nota pela mediana e variação entre passadas
  (selo de "resultado confiável" abaixo de 3%); tempo de frame medido pelo relógio da própria GPU.
- Presets Normal, Alta e Extrema em 1080p, 1440p e 4K; histórico comparando só resultados do mesmo preset e resolução.
- Referência: RX 9070, Alta 1440p = 878 pts (87,8 FPS), variação 0,5%.

**Overlay personalizável**
- Na aba Overlay, escolha o que aparece: FPS, frametime, 1% low, gráfico; GPU (uso, temperatura, hotspot, clock do núcleo,
  clock da memória, consumo, tensão, ventoinha, limitador NVIDIA); VRAM (usada, %, temperatura); CPU (uso, núcleo mais
  ocupado, temperatura, clock médio, clock máximo, consumo); RAM (GB, %); nome do jogo e hora. Atalhos SÓ FPS, PADRÃO e TUDO.
- Cada componente vira uma linha só com os itens escolhidos; a escolha fica salva e vale na hora.

**JOGOS**
- Novo atalho em Extras: **-allow_third_party_software** (CS2), que libera captura de jogo do OBS, ReShade e overlays
  bloqueados pelo modo confiável; o aviso sobre o Fator de Confiança aparece ao passar o mouse.

**Abertura mais rápida**
- A janela aparece em ~0,5 s (antes ~4,6 s). Informações do sistema, sensores e placa de vídeo carregam em paralelo,
  em segundo plano, e cada página é preenchida quando a sua parte fica pronta.
- O aviso "sem sensor da CPU" não aparece mais por engano enquanto o hardware ainda está sendo detectado.

**Correção · Overlay de jogos**
- O overlay agora fica por cima de jogos em janela sem borda que também se marcam como "sempre no topo"
  (ex.: GTA V e Cyberpunk 2077), inclusive depois de Alt+Tab.
- Aparece no monitor onde o jogo está, não só no monitor principal.
