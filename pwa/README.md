# CameraGuard PWA

Aplicativo instalável de consulta de MP4 enviados ao Google Drive pelo CameraGuard. A conta Google autoriza o acesso por arquivo (`drive.file`). O aplicativo busca os vídeos identificados pelo CameraGuard, exibe um calendário e reproduz os vídeos com requisições por intervalo de bytes. O token e os vídeos privados ficam fora do cache offline da PWA.

Nos arquivos atuais, o calendário usa a data de envio ao Drive e marca esse horário explicitamente. Para mostrar o horário da gravação e a duração na linha do tempo, o CameraGuard Desktop pode publicar as propriedades `recordedAt` (ISO 8601 com fuso) e `durationSeconds`. O calendário exibe os horários no fuso do dispositivo. Arquivos exportados e enviados pela API aparecem na consulta. Fragmentos HLS e arquivos apenas sincronizados pelo Drive Desktop não fazem parte deste catálogo.

## Configurar o GitHub Pages

1. Crie um cliente OAuth **Aplicativo da Web** no projeto Google Cloud `cameraguard-515716`. Autorize a origem JavaScript `https://hailton-reis.github.io`. Enquanto o projeto estiver em teste, use uma conta de teste cadastrada no Google Cloud.
2. Salve o **ID público** do cliente na variável de Actions `GOOGLE_OAUTH_WEB_CLIENT_ID` do repositório. O login no navegador usa o ID do cliente Web.
3. Em **Settings → Pages**, selecione **GitHub Actions** como origem. Depois de integrar a PWA à `main`, execute **Deploy CameraGuard PWA to GitHub Pages**.
4. Abra `https://hailton-reis.github.io/CameraGuard/`, entre com a mesma conta do Windows e confirme que um MP4 enviado pelo CameraGuard Desktop aparece e reproduz, inclusive ao avançar no vídeo em um celular.

## Executar localmente

Autorize `http://localhost:8080` no cliente Web e coloque o ID público em `pwa/config.js` na cópia de teste. Na raiz do repositório, rode `python3 -m http.server 8080 --bind 127.0.0.1` e abra `http://localhost:8080/pwa/`. No Safari móvel, use **Compartilhar → Adicionar à Tela de Início** para instalar a versão HTTPS.

A próxima etapa implementa a seleção de início e fim e o recorte MP4. A consulta depende de validar que os arquivos enviados pelo cliente Desktop ficam disponíveis ao cliente Web do mesmo projeto com o escopo por arquivo.
