# GMZ Opt V1 — Windows 10/11 Desktop Optimizer (.NET 8 + WPF)

Otimizador desktop portátil em **C# (.NET 8 + WPF)** para Windows 10/11 (`win-x64`), construído com arquitetura **100% User-Mode (Anti-Cheat Safe)**, **Zero Telemetria (LGPD)** e **Reversibilidade Integral**.

> **Créditos:** Created by [Gui.L](https://github.com/Guilmss/GMZ-Opt)

---

<img width="1212" height="796" alt="image" src="https://github.com/user-attachments/assets/b5e9ea49-2748-4869-8c51-ee184cbb9dfe" />


---

## Estrutura do Projeto (`src/`)

- `Views/` — Dashboard Bento-Grid V3 com hardware vetorizado animado, modais e conversores WPF.
- `ViewModels/` — Camada MVVM reativa e gerenciamento de estado da UI.
- `Services/` — Motores User-Mode (Sensores Híbridos PDH + NVAPI/ADLX, Limpeza ISO 25010, Modo Turbo, Watchdog Térmico, Presets, Rede/DNS, Grelha de Sistema, Automação de RAM, System Tray, Startup e Auto-Updater opcional via GitHub Releases).
- `Models/` — Contratos serializáveis para `factory_backup.json`, `preferences.json` e telemetria local.
- `Helpers/` — Interop nativo User-Mode (`PowrProf`, `ntdll`, `DXGI`), auditoria LGPD/Anti-Cheat e logger local anonimizado.
- `Resources/` — Paleta Dark Neon V3 (`ObsidianTheme.xaml`) e ícone oficial (`gmzopt.ico`).

---

## Compilação & Publicação Limpa (`./GMZOpt_Dist/GMZOpt.exe`)

```powershell
dotnet build .\src\GMZOpt.csproj -c Release
dotnet publish .\src\GMZOpt.csproj -c Release -r win-x64 --self-contained true
```

- Gera diretamente **`./GMZOpt_Dist/GMZOpt.exe`** (executável único portátil, `PublishSingleFile=true`, `IncludeNativeLibrariesForSelfExtract=true`, `DebugType=none`, `DebugSymbols=false`, `PathMap` determinístico sem `.pdb` e sem caminhos locais embutidos).
- Todos os dados do usuário (`factory_backup.json`, `preferences.json`, `presets.json` e `gmzopt_audit.log`) ficam isolados em **`%LOCALAPPDATA%\GMZOpt\`**, garantindo que o Auto-Updater (`%TEMP%\apply_update.cmd`) substitua apenas o `GMZOpt.exe` sem jamais sobrescrever ou apagar backups e preferências.

---

## Guia de Ofuscação Leve (.NET 8) sem Falsos Positivos AV / Anti-Cheat

Para dificultar a leitura direta em descompiladores (ILSpy/dnSpy) mantendo **zero falsos positivos** no Windows Defender, SmartScreen, Riot Vanguard, EasyAntiCheat e BattlEye:

1. **Abordagem Recomendada (Renomeação Simbólica Pós-Compile, Pré-SingleFile):**
   - Utilize apenas renomeação leve de metadados internos (`Obfuscar.GlobalTool` ou `ConfuserEx2` compatível com `.NET 8` apenas com preset `rename` em alfabeto ASCII simples `a-zA-Z`, nunca caracteres Unicode não-imprimíveis).
   - Aplique a etapa sobre `src\obj\Release\net8.0-windows\win-x64\GMZOpt.dll` (`BeforeTargets="ComputeFilesToPublish"`), deixando o host oficial da Microsoft (`singlefilehost.exe`) empacotar o binário final com cabeçalho PE íntegro.

2. **Técnicas Proibidas (Causam Alertas de Antivírus / Bloqueio Anti-Cheat):**
   - **Não utilizar** packers/compressores de PE nativo (UPX, Themida, VMProtect, MPRESS), *Anti-Debug / Anti-Tamper*, *Necrobit / Dynamic IL Encryption* (`Reflection.Emit` em memória) ou *Control-Flow Flattening* extremo.

3. **Exclusões Obrigatórias (`KeepPublicApi=true` / `[Obfuscation(Exclude = true)]`):**
   - **WPF / XAML (`InitializeComponent` e `{Binding}`):** preservar nomes públicos em `GMZOpt.Views.*`, `GMZOpt.Views.Controls.*`, `GMZOpt.Views.Converters.*` e todas as propriedades/comandos públicos de `GMZOpt.ViewModels.*` (resolvidos via Reflection pelo motor de DataBinding do WPF).
   - **Serialização JSON (`System.Text.Json`):** preservar os nomes das classes e propriedades públicas em `GMZOpt.Models.*` (`FactoryBackupState`, `UserPreferences` e sub-registros) e os DTOs de presets em `GamePresetManager` (`GamePresetProfile`, `GamePresetsStoreDocument`, `ShareablePresetPackage`, `ShareablePresetDto`). O `UpdateService` lê a API do GitHub via `JsonDocument` (`TryGetProperty`), não sendo afetado por renomeação interna.
   - **Compatibilidade com `apply_update.cmd`:** manter `AssemblyName` (`GMZOpt.exe`) e `Version` do manifesto PE inalterados para comparação de `System.Version` e substituição atômica pelo script do Auto-Updater.
