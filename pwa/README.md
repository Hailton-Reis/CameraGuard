# CameraGuard PWA

Aplicativo instalável de consulta de MP4 enviados ao Google Drive pelo CameraGuard. A conta Google autoriza acesso de leitura (`drive.readonly`) para localizar MP4 gravados por outro cliente OAuth. O aplicativo consulta os MP4 na pasta **CameraGuard - Capturas API** e reconhece arquivos identificados pelo envio do Windows. A biblioteca é consultada ao conectar, a cada minuto com a aba visível e pelo botão **Atualizar do Drive**. O player usa requisições por intervalo de bytes. O token e os vídeos privados ficam fora do cache offline da PWA. Configure `drive.readonly` na tela de consentimento da Google Auth Platform e confira os requisitos de verificação do escopo antes de disponibilizá-lo ao público.

Nos arquivos atuais, o calendário usa a data de envio ao Drive e marca esse horário explicitamente. Para mostrar o horário da gravação e a duração na linha do tempo, o CameraGuard Desktop pode publicar as propriedades `recordedAt` (ISO 8601 com fuso) e `durationSeconds`. O calendário exibe os horários no fuso do dispositivo. Arquivos exportados e enviados pela API aparecem na consulta. Fragmentos HLS e arquivos apenas sincronizados pelo Drive Desktop não fazem parte deste catálogo.

## Acompanhar a demonstração pelo GitHub Pages

Em **Settings → Pages**, selecione **GitHub Actions** em **Source**. A branch `feat/pwa-consulta` publica a demonstração em `https://hailton-reis.github.io/CameraGuard/preview/` a cada push que altera a PWA. Há um atraso enquanto o GitHub testa e publica. A demonstração verifica mudanças a cada 30 segundos com a aba ativa e recarrega quando a versão nova está pronta. A branch de desenvolvimento dispara o workflow **Publish CameraGuard PWA preview from main**. Ele publica a partir da `main` para respeitar a regra do ambiente `github-pages`.

A demonstração usa gravações fictícias para experimentar o calendário e o player. O Pages usa o ID público do cliente Web em `pwa/config.js`. A variável de Actions `GOOGLE_OAUTH_WEB_CLIENT_ID`, se definida, substitui esse ID na publicação. A validação com gravações particulares usa o cliente OAuth Web do projeto `cameraguard-515716`, com `https://hailton-reis.github.io` cadastrada como origem JavaScript e uma conta de teste enquanto o projeto Google estiver em teste.

## Executar localmente

Autorize `http://localhost:8080` no cliente Web e coloque o ID público em `pwa/config.js` na cópia de teste. Na raiz do repositório, rode `python3 -m http.server 8080 --bind 127.0.0.1` e abra `http://localhost:8080/pwa/`. No Safari móvel, use **Compartilhar → Adicionar à Tela de Início** para instalar a versão HTTPS.

A próxima etapa implementa a seleção de início e fim e o recorte MP4. A consulta depende de validar que os arquivos enviados pelo cliente Desktop ficam disponíveis ao cliente Web do mesmo projeto com o escopo por arquivo.

A biblioteca também reconhece playlists diárias `ASSISTIR_DIA_DD-MM-AAAA.m3u8`. Ao escolher um dia, resolve os fragmentos da árvore `epochs` e reproduz o HLS por meio do player nativo ou do hls.js 1.6.15 (licença em `vendor/hls.LICENSE`). A playlist e os fragmentos são carregados durante a sessão e ficam fora do cache offline.
