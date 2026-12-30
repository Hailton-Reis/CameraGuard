# CameraGuard Windows e gravador móvel

## Referência da auditoria

A tag pública v0.18.0 aponta para o commit b90942c. O executável instalado inicia em `CameraGuard.App.Program`, compõe os serviços de produção e abre `MainForm` com `CameraGuardApplicationContext`. A janela principal é WinForms. O projeto também habilita WPF, utilizado pelo player moderno.

O kit CMD RC8 distribui uma sobreposição para um build separado. Seu script define `StartupObject` como `CameraGuard.App.R10SafeWpfProgram` e inclui `CameraGuardModernShellWindow.xaml`. Essa janela de ensaio usa seus próprios recursos XAML, cartões, gradientes e navegação. A v0.18.0 levou uma navegação e uma paleta novas à janela WinForms existente. Os dois executáveis, portanto, têm composições visuais diferentes. A auditoria comparou os pontos de entrada e as fontes. Uma comparação controlada da captura e dos tempos no notebook ainda está pendente.

## Responsabilidades atuais

| Projeto | Responsabilidade |
|---|---|
| CameraGuard.App | Entrada Windows, janelas, bandeja, conexão com Google e coordenação da experiência. |
| CameraGuard.Core | Configuração, contratos e estados de gravação. |
| CameraGuard.Recording | Descoberta de dispositivos, coordenação de sessões, recuperação, seleção de encoder e processo FFmpeg. |
| CameraGuard.Infrastructure | SQLite, armazenamento, biblioteca/reprodução, atualização e infraestrutura de diagnósticos. |

C# e .NET 8 executam a interface e a coordenação. A captura Windows utiliza DirectShow e o processamento de mídia roda em um processo FFmpeg. Resolução, FPS, filtros, encoder por hardware ou software e escrita no disco são variáveis relevantes do custo da captura. Construção das janelas, atualização de controles e preparação de mídia também afetam os tempos percebidos. A auditoria ainda não mede quanto cada variável contribui no notebook alvo.

## Próxima candidata Windows

1. Usar o XAML do ensaio como referência visual para uma janela WPF de produção. Integrar gravação, histórico, configurações, bandeja e diagnóstico aos serviços reais. Preservar a biblioteca e o formato de armazenamento da instalação existente.
2. Usar o executável instalado como objeto do aceite visual. Conferir a janela principal, os estados de captura, o histórico e as configurações, com escala do Windows de 100% e 125%, teclado e janela reduzida.
3. Comparar a v0.18.0 e a candidata na mesma máquina, com webcam, microfone, configuração, resolução, FPS e duração equivalentes. Registrar também o encoder efetivamente usado e qualquer fallback. Usar `scripts/collect-runtime-metrics.ps1` para coletar CPU, memória e armazenamento e complementar com tempos de abertura da interface, início da gravação, primeiro quadro da reprodução, busca e exportação.
4. Rodar a bateria automatizada do instalador e concentrar o aceite de hardware em uma sessão de campo. Comparar os resultados antes de mudar codec, bitrate ou limites de memória.

## Gravador móvel

O primeiro marco é um app instalável que inicia e encerra uma gravação local com câmera e microfone, mostra claramente o estado e permite reproduzir o arquivo salvo. O modelo do aparelho e o uso com tela bloqueada ou outro aplicativo aberto determinam os requisitos em campo.

Para Android, a proposta inicial é Kotlin com CameraX para captura, armazenamento local e uma interface simples de gravação. Para iPhone, a proposta é Swift com AVFoundation. As restrições de câmera e microfone em segundo plano dependem da plataforma e do cenário. O protótipo precisa testar a condição de uso antes de prometer gravação prolongada.

As partes reaproveitáveis são o modelo de sessão, horário de captura, catálogo, regras de recuperação e contrato de arquivamento. A captura móvel usa as APIs da plataforma. O envio ao Drive entra depois que a gravação local e sua recuperação forem verificadas. O PWA segue como ferramenta de consulta.

- [CameraGuard v0.18.0](https://github.com/Hailton-Reis/CameraGuard/releases/tag/v0.18.0)
- [Android CameraX Video Capture](https://developer.android.com/media/camera/camerax/video-capture)
- [Android foreground service types](https://developer.android.com/develop/background-work/services/fgs/service-types)
- [Apple AVFoundation capture](https://developer.apple.com/documentation/avfoundation/capture-setup)
