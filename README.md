# SLT Full Test

Suíte completa de diagnóstico pré-boot, verificação de hardware, integridade do Windows e antivírus offline desenvolvida por **Maicon Nunes · Smells Like Tech**.

- **Portal oficial:** https://softwares.smellsliketech.com.br/apps/slt-full-test/
- **Repositório:** https://github.com/mikerock12/slt-full-test
- **Licença:** MIT (veja [LICENSE](LICENSE) e [THIRD_PARTY_LICENSES.md](THIRD_PARTY_LICENSES.md))

## O que o SLT Full Test faz

Ao abrir no Windows, você escolhe quais testes executar **após o reinício do computador, antes da abertura normal da área de trabalho do Windows**, garantindo acesso administrativo total e o máximo de memória RAM livre:

1. **Teste de Memória RAM Completo:** Algoritmos multi-padrão (March C-, Walking 1s/0s, Random XOR, Block Move, Bit-Fade e estresse de linhas) capazes de detectar bit-flips exatos (com máscara XOR e bit invertido), além de integração opcional com o Diagnóstico de Memória do Windows (`bcdedit /bootsequence {memdiag}`) e leitura automática dos resultados após o boot.
2. **Teste de CPU:** Estresse multicore com validação matemática determinística por núcleo (FP64, INT64, SIMD/VETOR e SHA-256 comparados contra assinatura esperada para flagrar erros silenciosos de cálculo) + suporte ao estresse LZMA do **7-Zip**.
3. **Teste de GPU:** Integração oficial com **memtest_vulkan** (VRAM e compute via Vulkan) com fallback nativo para placas sem Vulkan completo.
4. **Teste de Armazenamento:** Leitura S.M.A.R.T. profunda via **smartmontools (`smartctl`)** e WMI/CIM (`MSFT_StorageReliabilityCounter`), avaliação de desgaste/temperatura/setores críticos, varredura não destrutiva de leitura e latência e agendamento de `CHKDSK`.
5. **Integridade e Correção de Erros do Sistema:** Execução acompanhada de `DISM` (`/CheckHealth`, `/ScanHealth`, `/RestoreHealth`), `SFC /Scannow`, `CHKDSK /scan`, verificação de inicialização e auditoria de eventos críticos do sistema.
6. **Verificação Completa de Vírus (com atualização pré-reinício):**
   - Botão e opção automática para **atualizar as definições de antivírus antes do reinício** (`freshclam` do **ClamAV**, regras **YARA-X** e assinaturas do **Microsoft Defender**).
   - Ações completas sobre qualquer ameaça encontrada: **Colocar em Quarentena** (cofre isolado `.sltq` reversível), **Excluir Permanentemente** ou **Permitir no Dispositivo Indefinidamente** (lista de confiança por SHA-256 + caminho, revogável a qualquer momento).

## Diagnóstico Automático Pós-Reinício e Proteção Contra Quedas/BSOD

- Todos os testes gravam logs e checkpoints atômicos em disco com `FileOptions.WriteThrough` (`FlushFileBuffers`).
- O gatilho pré-boot se **desarma imediatamente ao iniciar** (zero risco de boot-loop).
- Quando o computador retorna ao Windows, o **SLT Full Test** abre automaticamente (`--post-reboot`) exibindo o resumo completo.
- **Se o PC desligar, travar ou der Tela Azul (BSOD) no meio de um teste**, o app detecta a sessão interrompida, lê o último checkpoint salvo antes da queda e cruza com o Event Log (`Kernel-Power 41`, `BugCheck 1001`, `WHEA-Logger`) e o minidump mais recente em `C:\Windows\Minidump\` para mostrar **por que falhou** e **os passos recomendados a seguir**.

## Projetos Open-Source e Oficiais Integrados

Veja todos os créditos, links e licenças em [THIRD_PARTY_LICENSES.md](THIRD_PARTY_LICENSES.md):
- **ClamAV** (`Cisco-Talos/clamav`, GPL-2.0)
- **YARA-X** (`VirusTotal/yara-x`, BSD-3-Clause) e **Signature-Base** (`Neo23x0/signature-base`)
- **memtest_vulkan** (`GpuZelenograd/memtest_vulkan`, MIT)
- **smartmontools** (`smartmontools/smartmontools`, GPL-2.0)
- **7-Zip** (`ip7z/7zip`, LGPL-2.1)
- Referências algorítmicas abertas: **Memtest86+** (`memtest86plus/memtest86plus`), **memtester** (`jnavila/memtester`) e **EMBER** (`elastic/ember`)
- Ferramentas oficiais do Windows: `DISM`, `SFC`, `CHKDSK`, `MpCmdRun`, `mdsched`, `bcdedit`, `ReAgentC`

## Como Compilar e Testar

Requisitos: Windows 10/11 x64, .NET 10 SDK (`10.0.x`), opcionalmente Inno Setup 6 para o instalador.

```powershell
dotnet test SltFullTest.slnx -c Release
.\scripts\build_release.ps1 -Configuration Release
```

## Avisos Importantes

- Requer privilégios de **Administrador** para agendamento pré-boot, leitura S.M.A.R.T., reparo `DISM`/`SFC`/`CHKDSK` e quarentena em pastas protegidas do sistema.
- Testes intensivos de RAM, CPU e GPU elevam consumo e temperatura; salve seu trabalho antes de agendar o reinício.
- O instalador não possui assinatura digital comercial e pode exibir aviso do Windows SmartScreen; confira sempre o SHA-256 publicado no portal oficial.
