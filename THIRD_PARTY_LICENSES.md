# Licenças e Créditos de Projetos de Terceiros (Open-Source e Oficiais)

O **SLT Full Test** é software livre sob licença MIT desenvolvido por **Maicon Nunes (Smells Like Tech)** e integra ou orquestra projetos oficiais e open-source reconhecidos pela comunidade. O código-fonte destes projetos externos não é republicado neste repositório; os binários oficiais podem ser baixados sob demanda pelo gerenciador interno de motores diretamente das releases oficiais do GitHub, com verificação de origem HTTPS e SHA-256.

---

## 1. Antivírus e Análise de Ameaças

| Projeto | Origem Oficial | Licença | Uso no SLT Full Test |
|---|---|---|---|
| **ClamAV** (`clamscan`, `freshclam`) | https://github.com/Cisco-Talos/clamav | GPL-2.0 | Motor antivírus offline/pré-boot e atualizador oficial de assinaturas (`freshclam`) antes do reinício. |
| **YARA-X** (`yr`) | https://github.com/VirusTotal/yara-x | BSD-3-Clause | Motor de detecção por regras heurísticas e padrões binários. |
| **Signature-Base (YARA Rules)** | https://github.com/Neo23x0/signature-base | Detection Rule License 1.1 | Conjunto de regras YARA comunitárias abertas (opcional, baixado pelo usuário). |
| **EMBER / Static PE Security Research** | https://github.com/elastic/ember · https://huggingface.co/models?search=malware | MIT / Pesquisa Aberta | Referência aberta de características estáticas de executáveis PE (entropia de seções, imports suspeitos, anomalias estruturais) usadas no motor heurístico integrado. |
| **Microsoft Defender CLI (`MpCmdRun.exe`)** | Nativo do Microsoft Windows | Componente oficial do SO | Complemento opcional para atualização de assinaturas (`-SignatureUpdate`) e varredura nativa do Windows. |

---

## 2. Diagnóstico de Hardware (RAM, CPU, GPU e Armazenamento)

| Projeto | Origem Oficial | Licença | Uso no SLT Full Test |
|---|---|---|---|
| **Memtest86+** (algoritmos e opção bare-metal) | https://github.com/memtest86plus/memtest86plus | GPL-2.0 | Referência algorítmica (March C-, Walking 1s/0s, Random XOR, Block Move, Bit-Fade) e integração opcional para preparação de mídia bare-metal. |
| **memtester** (algoritmos de padrão de memória) | https://github.com/jnavila/memtester | GPL-2.0 | Referência algorítmica para padrões de estresse e detecção de bit-flip em RAM alocada. |
| **memtest_vulkan** | https://github.com/GpuZelenograd/memtest_vulkan | MIT | Teste oficial open-source de memória VRAM e compute de GPU via Vulkan, detectando bit-flips e erros de vídeo. |
| **smartmontools (`smartctl`)** | https://github.com/smartmontools/smartmontools | GPL-2.0 | Diagnóstico profundo S.M.A.R.T. para SSDs NVMe/SATA e HDDs, desgaste, setores realocados/pendentes e autotestes. |
| **7-Zip (`7z`)** | https://github.com/ip7z/7zip | LGPL-2.1 / BSD-3-Clause | Estresse opcional de CPU e subsistema de memória/cache via benchmark LZMA (`7z b`). |

---

## 3. Runtime, Framework e Ferramentas do Sistema

| Componente | Origem Oficial | Licença | Uso |
|---|---|---|---|
| **.NET 10 Runtime & WPF** | https://github.com/dotnet/runtime · https://github.com/dotnet/wpf | MIT | Plataforma de execução do aplicativo desktop e do runner pré-boot. |
| **xUnit** | https://github.com/xunit/xunit | Apache-2.0 | Suíte de testes automatizados (somente desenvolvimento/CI). |
| **Inno Setup** | https://jrsoftware.org/isinfo.php | Inno Setup License | Empacotamento do instalador Windows. |
| **Ferramentas Nativas Windows** (`DISM`, `SFC`, `CHKDSK`, `mdsched`, `bcdedit`, `ReAgentC`) | Microsoft Windows | Componente oficial do SO | Integridade da imagem do sistema, reparo de arquivos, verificação de volumes, Diagnóstico de Memória do Windows e agendamento pré-boot. |
