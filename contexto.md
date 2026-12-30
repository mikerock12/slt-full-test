# Contexto do Projeto — SLT Full Test

## 1. Visão Geral
- **Nome:** SLT Full Test
- **Autor:** Maicon Nunes · Smells Like Tech (`© 2026`)
- **Repositório público:** `https://github.com/mikerock12/slt-full-test`
- **Portal oficial:** `https://softwares.smellsliketech.com.br/apps/slt-full-test/`
- **API de atualizações (Portal):** `https://softwares.smellsliketech.com.br/api/releases/slt-full-test`
- **Plataforma:** Windows 10 e 11 x64 (.NET 10 self-contained, WPF + Runner CLI pré-boot)
- **Versão alvo inicial:** `1.0.0`

## 2. Origem e Motivação
O projeto nasceu da necessidade real de diagnosticar reinícios inesperados e bit-flips intermitentes de memória RAM em estações Windows, combinando em uma única ferramenta brasileira (PT-BR) tudo que um técnico ou usuário avançado precisa ao reiniciar o PC antes de carregar o ambiente completo do Windows:
- **Memória RAM completa** (padrões multi-passada com detecção exata de bit-flip + máscara XOR e integração com o Diagnóstico de Memória do Windows / Memtest86+);
- **CPU** (estresse multicore determinístico com verificação matemática por núcleo + suporte opcional ao benchmark LZMA do 7-Zip);
- **GPU** (integração oficial com `memtest_vulkan` para VRAM/compute + fallback nativo em compute/buffer);
- **Armazenamento** (integração oficial com `smartctl`/smartmontools + WMI/CIM Storage Reliability + leitura sequencial/aleatória não destrutiva e agendamento `CHKDSK`);
- **Integridade e Correção do Sistema Windows** (`DISM /CheckHealth`, `/ScanHealth`, `/RestoreHealth`, `SFC /Scannow`, `CHKDSK /scan`, verificação de Boot/BCD e análise de eventos críticos);
- **Verificação Completa de Vírus** (atualização pré-reinício de assinaturas via ClamAV `freshclam`, regras YARA-X e Microsoft Defender `MpCmdRun`, varredura offline/pré-boot e ações pós-varredura: **Quarentena**, **Excluir** ou **Permitir no dispositivo indefinidamente**).

## 3. Decisões Arquiteturais (ADRs Resumidas)
- **ADR-001 — Arquitetura em 2 Executáveis (`SLT-Full-Test.exe` + `SltFullTest.Runner.exe`):** A interface WPF permanece leve para o planejamento, revisão de relatórios, quarentena e atualização; o `Runner` console roda no ambiente pré-boot (Session 0 `SYSTEM` via tarefa `ONSTARTUP` ou modo Pré-Desktop visível, além de suportar agendamento one-shot nativo `bcdedit /bootsequence {memdiag}` e `autochk`/`WinRE`), liberando o máximo de RAM e recursos.
- **ADR-002 — Auto-Desarme Imediato (Zero Boot-Loop):** Na primeira ação ao iniciar o `Runner`, o gatilho de pré-boot é desarmado e o estado muda de `ARMED` para `RUNNING` em disco (`WriteThrough`). Se ocorrer queda de energia, travamento ou Tela Azul (BSOD) durante qualquer teste, o próximo boot volta normalmente ao Windows e o `RunOnce` abre `SLT-Full-Test.exe --post-reboot` diretamente na tela de diagnóstico da falha.
- **ADR-003 — Journal Crash-Resilient + Pós-Morte Automático:** Cada teste grava checkpoints frequentes com `FileOptions.WriteThrough`. Se uma sessão ficar sem marcador `COMPLETED`, o `CrashPostMortemAnalyzer` lê o último checkpoint, consulta o Event Log do Windows (`Kernel-Power 41`, `BugCheck 1001`, `WHEA-Logger`, `MemoryDiagnostics-Results`) e inspeciona cabeçalhos de minidumps recentes (`C:\Windows\Minidump\*.dmp`), traduzindo o achado em causa provável e passos objetivos em português.
- **ADR-004 — Motores Open-Source Oficiais sob Demanda:** Projetos externos (`Cisco-Talos/clamav`, `VirusTotal/yara-x`, `Neo23x0/signature-base`, `GpuZelenograd/memtest_vulkan`, `smartmontools/smartmontools`, `ip7z/7zip`) são mantidos com seus créditos completos e baixados diretamente das releases oficiais do GitHub para `%ProgramData%\SLTFullTest\engines\` com validação de URL/HTTPS e registro de SHA-256, enquanto os motores nativos integrados garantem funcionamento imediato mesmo offline.
- **ADR-005 — Sem Drivers de Kernel de Terceiros (Anti-Falso-Positivo):** Telemetria de hardware usa WMI/CIM, Performance Counters e `smartctl` oficial, evitando embutir `WinRing0.sys` para não disparar alertas de antivírus/EDR.

## 4. Estado Atual
- **Publicada a versão `v1.0.0` (30/12/2026):**
  - **Repositório público:** `https://github.com/mikerock12/slt-full-test` (PR #1 merge `2a69740`, CI `52787200908` PASS, Release `v1.0.0` `52787644307` PASS).
  - **Release oficial `v1.0.0`:**
    - `SLT-Full-Test-Setup-1.0.0.exe` — 91.647.097 B · SHA-256 `a3037464d62e2ec00fd9859519a7957ada079e413a30f3743f47d587cc72d794`
    - `SLT-Full-Test-Portable-1.0.0-win-x64.zip` — 93.069.894 B · SHA-256 `b34000db621186f5c939acea7da24cd47ba3cdcb3391746b7ce6db7fc49997e4`
    - `SHA256SUMS.txt` — 203 B · SHA-256 `4173cf84a441b871acd2939db41d9ce0feac515449f6dcbd63d1bd5c6876a4af`
  - **Portal de apps:** PR #206 (`62a27dd`), `npm run verify` 85/85 testes, Worker `b885262a-2f43-42ce-b27e-3211fc3b81fe`, produção conferida via HTTPS em `https://softwares.smellsliketech.com.br/apps/slt-full-test/` (API `200`, download `302`, área privada `401`).
  - **Backup privado no Google Drive:** 9 arquivos (308.617.364 B) verificados por releitura SHA-256, extração ZIP e `git clone` + `git fsck --full` dos dois bundles (recibo privado mantido exclusivamente em `.work/`).
- **Limites conhecidos declarados com transparência:** Agendamento de reinício real na máquina de desenvolvimento não foi disparado durante a suíte automatizada (validado via abstrações injetáveis + smoke real do `SltFullTest.Runner.exe` com `--no-reboot`); homologação física completa de ciclos reais de reinício/BSOD e de GPUs Vulkan variadas permanece dependente do hardware de cada máquina.
