# SLT Full Test — Guia de Arquitetura e Colaboração (`AGENTS.md`)

Leia `contexto.md`, `README.md` e `THIRD_PARTY_LICENSES.md` antes de alterar o projeto.

## 1. Propósito do Projeto
O **SLT Full Test** é uma suíte de diagnóstico completo de hardware, integridade do Windows e verificação antivírus **pré-boot** para Windows 10/11 x64, criada por **Maicon Nunes · Smells Like Tech** e publicada no portal `https://softwares.smellsliketech.com.br/apps/slt-full-test/`.

Seu diferencial central é agendar uma bateria de testes para rodar **logo após o reinício do computador, antes da abertura normal da área de trabalho do Windows** (acesso administrativo/SYSTEM total e máxima memória livre), gravando checkpoints atômicos em disco com `FileOptions.WriteThrough` (`FlushFileBuffers`). Assim:
1. Ao finalizar os testes e voltar ao Windows, o aplicativo abre automaticamente (`--post-reboot`) e apresenta o resumo completo, diagnóstico em português e gerenciador de quarentena.
2. **Se o PC travar, reiniciar bruscamente, desligar ou sofrer Tela Azul (BSOD) no meio de qualquer teste**, o mecanismo pré-boot **já se desarmou na entrada** (garantia anti-loop de boot), o Windows volta normalmente, o app abre sozinho e cruza o último checkpoint gravado no journal com o Event Log (`Kernel-Power 41`, `BugCheck 1001`, `WHEA-Logger`, `MemoryDiagnostics-Results`) e o minidump mais recente em `C:\Windows\Minidump\` para explicar **por que falhou** e **quais passos seguir**.

---

## 2. Mapa de Pastas e Responsabilidades

| Caminho | Responsabilidade |
|---|---|
| `src/SltFullTest.Core/` | Contratos, modelos, journal crash-resilient (`SessionJournal`), agendador pré-boot (`PreBootScheduler`), analisador pós-falha (`CrashPostMortemAnalyzer`), cofre de quarentena/exclusão/permissão indefinida (`QuarantineManager`), catálogo/downloader de motores open-source (`EngineCatalog`, `EngineProvisioner`), motores de diagnóstico (`RamTestEngine`, `CpuTestEngine`, `GpuTestEngine`, `StorageTestEngine`, `SystemIntegrityEngine`, `AntivirusEngine`) e verificador de atualização pelo portal (`PortalUpdateChecker`). |
| `src/SltFullTest.Runner/` | Executável console leve (`SltFullTest.Runner.exe`) executado no pré-boot (Session 0 SYSTEM ou Pré-Desktop), com auto-desarme imediato antes de iniciar testes, gravação contínua `WriteThrough`, suporte a `--session <id>` e reinício controlado ao finalizar. |
| `src/SltFullTest.App/` | Aplicativo desktop WPF (.NET 10 x64, `SLT-Full-Test.exe`), tema escuro/laranja Smells Like Tech: abas de Planejamento & Agendamento Pré-Boot, Resultados & Diagnóstico Pós-Falha, Antivírus & Quarentena, Motores Open-Source & Créditos, além da janela `Sobre` com dados do criador e verificação de atualização pelo portal. |
| `tests/SltFullTest.Tests/` | Testes automatizados xUnit cobrindo journal crash-resilient, detecção de interrupção/queda, quarentena/restauração/allowlist, análise de padrões RAM/bit-flip, planos pré-boot, catálogo de motores e comparador de versões do portal. |
| `assets/` | Ícone próprio (`app-icon.png`, `app.ico` multi-resolução 16..256 px) e capturas reais da interface (`docs/slt-full-test-preview.png`). |
| `installer/` | Script Inno Setup (`SltFullTest.Installer.iss`) para gerar o instalador oficial `SLT-Full-Test-Setup-<versão>.exe`. |
| `scripts/` | Scripts de automação: `generate_icons.py`, `build_release.ps1` (publish self-contained + Inno Setup + ZIP portátil + `SHA256SUMS.txt`). |
| `.github/workflows/` | Pipeline CI/Release oficial (`ci.yml`) para build, testes e publicação de artefatos com checksums. |

---

## 3. Regras Obrigatórias de Segurança e Confiabilidade
1. **Garantia Zero Boot-Loop:** O runner pré-boot DEVE desarmar a tarefa/gatilho de boot **antes** de executar qualquer teste de estresse ou varredura. Nunca alterar `Winlogon\Shell` de forma persistente sem mecanismo atômico one-shot.
2. **Persistência Crash-Proof:** Todo evento de início de teste, progresso/passada, erro detectado e conclusão deve ser gravado com `FileOptions.WriteThrough` (flush em disco) no `journal.jsonl` e no `session-state.json` (escrita atômica via `.tmp` + replace).
3. **Sem Drivers de Kernel Suspeitos:** Não embutir drivers de kernel como `WinRing0.sys` no executável principal para evitar bloqueios por antivírus/EDR (Defender/Malwarebytes) e vulnerabilidades BYOVD. Leituras de sensores usam APIs oficiais do Windows (WMI/CIM/PDH) e `smartctl` oficial quando instalado.
4. **Testes Não Destrutivos por Padrão:** Testes de armazenamento executam somente leitura/SMART/verificação de latência e `CHKDSK` seguro; nunca formatam ou gravam em blocos brutos de discos do usuário.
5. **Quarentena Segura e Reversível:** Arquivos colocados em quarentena são encapsulados com cabeçalho neutro `.sltq` (não executável), armazenados com manifesto SHA-256 em `%ProgramData%\SLTFullTest\Quarantine\`, podendo ser restaurados, excluídos definitivamente ou movidos para a lista de **permissão indefinida** (por SHA-256 + caminho normalizado).
6. **Honestidade Técnica:** Nunca declarar homologação em hardware físico ou execução de reinício real na máquina de desenvolvimento sem evidência real. Testes automatizados nunca reiniciam o host nem modificam o BCD/registro real do PC de desenvolvimento (usar abstrações injetáveis/simulação nos testes).
7. **Privacidade:** Nunca versionar `DIAGNOSTICO_REINICIOS_PC.md`, logs pessoais do PC, recibos privados do Google Drive ou tokens em commits públicos.
8. **Registro Obrigatório:** Ao final de toda tarefa, atualizar `AGENTS.md` e `contexto.md` com o resumo das mudanças, verificações executadas, pendências e responsável.

---

## 4. Registro de Tarefas
- **2026-12-30 / Entrega v1.0.0 Publicada:** Repositório público `mikerock12/slt-full-test` criado; PR #1 (`feat/slt-full-test-1.0.0`) mesclado em `2a69740` com CI aprovado (`52787200908`, 8/8 testes xUnit + build self-contained + Inno Setup + ZIP portátil). Release estável `v1.0.0` publicada automaticamente pelo GitHub Actions (`52787644307`): `SLT-Full-Test-Setup-1.0.0.exe` (91.647.097 B, SHA-256 `a3037464d62e2ec00fd9859519a7957ada079e413a30f3743f47d587cc72d794`), `SLT-Full-Test-Portable-1.0.0-win-x64.zip` (93.069.894 B, SHA-256 `b34000db621186f5c939acea7da24cd47ba3cdcb3391746b7ce6db7fc49997e4`) e `SHA256SUMS.txt`. Smoke real do `SltFullTest.Runner.exe` (exit 0: 64 MB RAM 5 padrões + 239.489 ciclos CPU + 7-Zip LZMA + AV) e captura real da interface WPF (`docs/slt-full-test-preview.png`) aprovados. Portal `mikerock12/softwares-smells-like-tech` atualizado em clone isolado preservando os cinco submódulos (PR #206, merge `62a27dd`, `npm run verify` 85/85 testes + build 14 apps/4 games + dry-run, Worker `b885262a-2f43-42ce-b27e-3211fc3b81fe`). Produção conferida via HTTPS (`/` 200, `/apps/slt-full-test/` 200, `/media/slt-full-test.png` 200, `/api/releases/slt-full-test` 200 com SHA-256 oficial, `/download/slt-full-test` 302 para o instalador oficial e `/server/download` 401). Backup privado criado e verificado no Google Drive (9 arquivos, 308.617.364 B: fontes, bundles clonados com `git fsck --full`, assets oficiais `v1.0.0`, snapshot do portal e manifesto SHA-256 com releitura idêntica; recibo privado somente em `.work/`). Pendências: ciclos reais de reinício pré-boot e BSOD físico em bancada continuam dependentes da máquina do usuário. Responsável: Antigravity.
