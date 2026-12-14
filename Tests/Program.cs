using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MP3LocalDownloader.Models;
using MP3LocalDownloader.Services;

namespace MP3LocalDownloader.SmokeTests;

internal static class Program
{
    private static string _ffmpeg = string.Empty;
    private static string _ffprobe = string.Empty;
    private static string _audioSource = string.Empty;
    private static string _videoSource = string.Empty;

    private static async Task<int> Main(string[] args)
    {
        if (args.Length > 1 && args[0] == "--verify-urls")
        {
            await VerifyLiveUrlsAsync(args.Skip(1).Select(url => new Uri(url)).ToArray());
            return 0;
        }
        if (args.Contains("--queue-only", StringComparer.Ordinal))
        {
            await TestSequentialQueueAsync();
            Console.WriteLine("O teste da fila sequencial passou.");
            return 0;
        }
        if (args.Contains("--ignore-config", StringComparer.Ordinal))
            return await RunFakeYtDlpAsync(args);
        if (args.Contains("--version", StringComparer.Ordinal) || args.Contains("-version", StringComparer.Ordinal))
        {
            Console.WriteLine("smoke-fake 1.0");
            return 0;
        }

        try
        {
            await RunSmokeTestsAsync();
            Console.WriteLine("Todos os smoke tests passaram.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static async Task VerifyLiveUrlsAsync(Uri[] urls)
    {
        var root = Path.Combine(FindRepositoryRoot(), "artifacts", $"live-verification-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var applicationDirectory = await PortableToolsBundle.PrepareAsync();
            var tools = await DependencyChecker.CheckAsync(applicationDirectory, CancellationToken.None);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var service = new DownloadService();
            var progress = new InlineProgress<DownloadStatus>();
            foreach (var url in urls)
            {
                var batch = await service.DownloadAsync(new DownloadRequest(url, root, DownloadFormat.Mp3, 192, DownloadPlaylist: false),
                    tools, progress, timeout.Token);
                Assert(batch.Files.Count == 1 && batch.ExistingFiles.Count == 0 && !batch.WasPartial,
                    $"O link {url} deve baixar somente sua própria música na mesma pasta dos anteriores.");
                Console.WriteLine($"Download real confirmado: {batch.Files[0].Title}");
            }
            var duplicate = await service.DownloadAsync(new DownloadRequest(urls[0], root, DownloadFormat.Mp3, 192, DownloadPlaylist: false),
                tools, progress, timeout.Token);
            Assert(duplicate.Files.Count == 0 && duplicate.ExistingFiles.Count == 1 && duplicate.Failures.Count == 0,
                "Somente a repetição do mesmo link deve indicar arquivo existente.");
            Console.WriteLine("Links reais em sequência e repetição validados.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task RunSmokeTestsAsync()
    {
        await TestSequentialQueueAsync();
        var repositoryRoot = FindRepositoryRoot();
        var toolsApplication = PortableToolsBundle.ResolveDevelopmentApplicationDirectory(
            AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)) ?? repositoryRoot;
        var toolsDirectory = Path.Combine(toolsApplication, "tools");
        _ffmpeg = Path.Combine(toolsDirectory, "ffmpeg.exe");
        _ffprobe = Path.Combine(toolsDirectory, "ffprobe.exe");
        Assert(File.Exists(_ffmpeg) && File.Exists(_ffprobe), "FFmpeg e ffprobe precisam estar em tools/ ou no cache portátil para os smoke tests.");

        var testRoot = Path.Combine(repositoryRoot, "artifacts", $"smoke-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(testRoot);
        try
        {
            Console.WriteLine("Testando localização de ferramentas na execução local…");
            TestDevelopmentToolResolution(testRoot);

            _audioSource = Path.Combine(testRoot, "audio-source.wav");
            _videoSource = Path.Combine(testRoot, "video-source.mkv");
            await CreateFixturesAsync();
            TestCompletedPathResolution(testRoot);
            await TestRealSequentialDownloadsAsync(testRoot, toolsDirectory);
            Environment.SetEnvironmentVariable("MP3LD_TEST_AUDIO_SOURCE", _audioSource);
            Environment.SetEnvironmentVariable("MP3LD_TEST_VIDEO_SOURCE", _videoSource);
            Environment.SetEnvironmentVariable("MP3LD_TEST_FFMPEG", _ffmpeg);

            var destination = Path.Combine(testRoot, "downloads");
            Directory.CreateDirectory(destination);
            var fakeYtDlp = Environment.ProcessPath ?? throw new InvalidOperationException("Não foi possível localizar o executável do smoke test.");
            Console.WriteLine("Testando verificador de dependências e sintaxe de runtime…");
            var mockApplicationDirectory = Path.Combine(testRoot, "mock-app");
            var mockToolsDirectory = Path.Combine(mockApplicationDirectory, "tools");
            Directory.CreateDirectory(mockToolsDirectory);
            foreach (var name in new[] { "yt-dlp.exe", "ffmpeg.exe", "ffprobe.exe", "deno.exe" })
                File.Copy(fakeYtDlp, Path.Combine(mockToolsDirectory, name));
            foreach (var extension in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
            {
                var fileName = "MP3LocalDownloader.SmokeTests" + extension;
                File.Copy(Path.Combine(AppContext.BaseDirectory, fileName), Path.Combine(mockToolsDirectory, fileName));
            }
            await DependencyChecker.CheckAsync(mockApplicationDirectory, CancellationToken.None);
            await RunToolAsync(Path.Combine(toolsDirectory, "yt-dlp.exe"), ["--ignore-config", "--js-runtimes", $"deno:{fakeYtDlp}", "--version"]);

            var tools = new ToolPaths(toolsDirectory, fakeYtDlp, _ffmpeg, _ffprobe, fakeYtDlp);
            var service = new DownloadService();
            var progress = new InlineProgress<DownloadStatus>();

            Console.WriteLine("Testando playlist MP3 a 256 kbps…");
            var completedDuringDownload = new List<DownloadResult>();
            var mp3Batch = await service.DownloadAsync(
                new DownloadRequest(new Uri("https://smoke.test/playlist-mp3?list=smoke-mp3"), destination, DownloadFormat.Mp3, 256),
                tools, progress, CancellationToken.None,
                result =>
                {
                    Assert(File.Exists(result.FilePath), "Cada arquivo concluído deve ser colocado no destino antes da próxima faixa.");
                    if (completedDuringDownload.Count == 0)
                    {
                        var nextTrack = Path.Combine(Path.GetDirectoryName(result.FilePath)!, "02 - Outra faixa.mp3");
                        Assert(!File.Exists(nextTrack), "A primeira faixa deve ser registrada antes de a segunda terminar.");
                    }
                    completedDuringDownload.Add(result);
                    return Task.CompletedTask;
                });
            var mp3Results = mp3Batch.Files;
            Assert(mp3Results.Count == 2, "A playlist MP3 simulada deveria produzir dois arquivos.");
            Assert(completedDuringDownload.Count == 2,
                $"Cada faixa deve ser notificada assim que termina. Notificadas: {string.Join(" | ", completedDuringDownload.Select(result => result.Title))}");
            Assert(mp3Results.All(result =>
                    Path.GetDirectoryName(result.FilePath) == Path.Combine(destination, "Playlist de teste")),
                "Os itens MP3 devem ficar em uma única subpasta com o nome da playlist.");
            var mp3Rate = await ProbeBitrateAsync(_ffprobe, mp3Results[0].FilePath, audio: true);
            Assert(Math.Abs(mp3Rate - 256000) < 20000, $"Bitrate MP3 fora do esperado: {mp3Rate} bps.");
            Assert(progress.Items.Any(status => status.Message?.Contains("item 1/2", StringComparison.OrdinalIgnoreCase) == true),
                "O progresso deve informar o item atual e o total da playlist.");
            Assert(progress.Items.Any(status => status.Message?.Contains("Baixando item 1/2", StringComparison.OrdinalIgnoreCase) == true),
                "O status deve indicar que o item atual está sendo baixado.");
            Assert(progress.Items.Any(status => status.Message?.Contains("01 - Faixa teste", StringComparison.OrdinalIgnoreCase) == true),
                "O status deve mostrar o nome da faixa atual.");
            Assert(progress.Items.Any(status => status.Message?.Contains("Downloads concluídos: 2/2", StringComparison.OrdinalIgnoreCase) == true),
                "O progresso deve informar quantos itens já foram concluídos. Mensagens: " +
                string.Join(" | ", progress.Items.Select(status => status.Message).Where(message => message is not null)));
            Assert(progress.Items.Any(status => status.Stage == DownloadStage.Converting),
                "O progresso deve indicar a etapa de conversão de áudio.");

            Console.WriteLine("Testando link de faixa com parâmetro de playlist…");
            var singleTrack = await service.DownloadAsync(
                new DownloadRequest(
                    new Uri("https://www.youtube.com/watch?v=track&list=smoke-mp3"),
                    Path.Combine(testRoot, "single-track"),
                    DownloadFormat.Mp3,
                    192, DownloadPlaylist: false),
                tools, progress, CancellationToken.None);
            Assert(singleTrack.Files.Count == 1, "Um link de faixa com parâmetro de playlist deve baixar somente uma faixa.");
            Assert(Path.GetDirectoryName(singleTrack.Files[0].FilePath) == Path.GetFullPath(Path.Combine(testRoot, "single-track")),
                "Uma faixa individual deve ser salva diretamente na pasta de destino.");
            var shortSingleTrack = await service.DownloadAsync(
                new DownloadRequest(
                    new Uri("https://youtu.be/track?list=smoke-mp3"),
                    Path.Combine(testRoot, "short-single-track"),
                    DownloadFormat.Mp3,
                    192, DownloadPlaylist: false),
                tools, progress, CancellationToken.None);
            Assert(shortSingleTrack.Files.Count == 1, "Um link curto de faixa com parâmetro de playlist deve baixar somente uma faixa.");
            Assert(Path.GetDirectoryName(shortSingleTrack.Files[0].FilePath) == Path.GetFullPath(Path.Combine(testRoot, "short-single-track")),
                "Uma faixa individual com link curto deve ser salva diretamente na pasta de destino.");
            Console.WriteLine("Testando playlist inteira em link de vídeo, link curto e link com índice…");
            foreach (var playlistUrl in new[]
            {
                "https://www.youtube.com/watch?v=track&list=smoke-mp3",
                "https://youtu.be/track?list=smoke-mp3&index=2",
                "https://www.youtube.com/watch?v=track&list=smoke-mp3&index=2&start_radio=1"
            })
            {
                var playlistDestination = Path.Combine(testRoot, $"full-playlist-{Guid.NewGuid():N}");
                var wholePlaylist = await service.DownloadAsync(
                    new DownloadRequest(new Uri(playlistUrl), playlistDestination, DownloadFormat.Mp3, 192),
                    tools, progress, CancellationToken.None);
                Assert(wholePlaylist.Files.Count == 2 && wholePlaylist.Files.All(result =>
                        Path.GetDirectoryName(result.FilePath) == Path.Combine(playlistDestination, "Playlist de teste")),
                    "Um link de vídeo com playlist deve baixar todos os itens na mesma subpasta por padrão.");
            }
            Console.WriteLine("Testando mix do YouTube…");
            var mixBatch = await service.DownloadAsync(
                new DownloadRequest(
                    new Uri("https://www.youtube.com/watch?v=track&list=RDsmoke"),
                    Path.Combine(testRoot, "mix"),
                    DownloadFormat.Mp3,
                    192),
                tools, progress, CancellationToken.None);
            Assert(mixBatch.Files.Count == 2, "Links de mix do YouTube devem continuar baixando a lista inteira.");
            var singleMix = await service.DownloadAsync(
                new DownloadRequest(new Uri("https://www.youtube.com/watch?v=track&list=RDsmoke"),
                    Path.Combine(testRoot, "single-mix"), DownloadFormat.Mp3, 192, DownloadPlaylist: false),
                tools, progress, CancellationToken.None);
            Assert(singleMix.Files.Count == 1, "Desmarcar playlist inteira deve permitir baixar somente o vídeo de um mix.");

            Console.WriteLine("Testando playlist MP4 a 320p…");
            progress.Clear();
            var completedVideosDuringDownload = new List<DownloadResult>();
            var mp4Batch = await service.DownloadAsync(
                new DownloadRequest(new Uri("https://smoke.test/playlist-mp4?list=smoke-mp4"), destination, DownloadFormat.Mp4, 192, 320),
                tools, progress, CancellationToken.None,
                result =>
                {
                    Assert(File.Exists(result.FilePath), "Cada vídeo convertido deve entrar no histórico antes da próxima conversão.");
                    completedVideosDuringDownload.Add(result);
                    return Task.CompletedTask;
                });
            var mp4Results = mp4Batch.Files;
            Assert(mp4Results.Count == 2, "A playlist MP4 simulada deveria produzir dois arquivos.");
            Assert(completedVideosDuringDownload.Count == 2, "Cada vídeo convertido deve ser notificado separadamente.");
            Assert(mp4Results.All(result => result.FilePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)), "A saída de vídeo precisa usar MP4.");
            Assert(mp4Results.All(result =>
                    Path.GetDirectoryName(result.FilePath) == Path.Combine(destination, "Playlist de teste")),
                "Os itens MP4 devem ficar em uma única subpasta com o nome da playlist.");
            var codec = await ProbeVideoCodecAsync(_ffprobe, mp4Results[0].FilePath);
            Assert(string.Equals(codec, "h264", StringComparison.OrdinalIgnoreCase), $"O codec de vídeo esperado era H.264, recebido: {codec}.");
            var (videoWidth, videoHeight) = await ProbeVideoDimensionsAsync(_ffprobe, mp4Results[0].FilePath);
            Assert(videoHeight == 320 && videoWidth <= 570, $"A saída MP4 deveria ser no máximo 320p mantendo proporção, recebida: {videoWidth}x{videoHeight}.");

            var videoHash = await FileHashAsync(mp4Results[0].FilePath);
            var repeatedVideo = await service.DownloadAsync(
                new DownloadRequest(new Uri("https://smoke.test/playlist-mp4?list=smoke-mp4"), destination, DownloadFormat.Mp4, 192, 320),
                tools, progress, CancellationToken.None);
            Assert(repeatedVideo.Files.Count == 0 && repeatedVideo.ExistingFiles.Count == 2 && repeatedVideo.Failures.Count == 0 &&
                   videoHash == await FileHashAsync(mp4Results[0].FilePath),
                "Vídeos existentes também devem ser preservados e informados sem falha.");

            Console.WriteLine("Testando conclusão parcial de playlist…");
            var partialDestination = Path.Combine(testRoot, "partial");
            Directory.CreateDirectory(partialDestination);
            var failuresReportedDuringDownload = new List<DownloadFailure>();
            var partialBatch = await service.DownloadAsync(
                new DownloadRequest(new Uri("https://smoke.test/partial?list=smoke-partial"), partialDestination, DownloadFormat.Mp3, 192),
                tools, progress, CancellationToken.None,
                onItemFailed: failure =>
                {
                    failuresReportedDuringDownload.Add(failure);
                    return Task.CompletedTask;
                });
            Assert(partialBatch.WasPartial && partialBatch.Files.Count == 1, "Arquivos concluídos devem ser preservados quando outro item da playlist falha.");
            Assert(failuresReportedDuringDownload.Count == 1, "Uma faixa com falha deve ser reportada antes de o lote terminar.");
            Assert(partialBatch.Failures.Count == 1 &&
                   partialBatch.Failures[0].Title.Contains("Outra faixa", StringComparison.OrdinalIgnoreCase) &&
                   partialBatch.Failures[0].Reason.Contains("indisponivel", StringComparison.OrdinalIgnoreCase),
                "A falha parcial deve registrar o item e um motivo legível. Registro: " +
                string.Join(" | ", partialBatch.Failures.Select(failure => $"{failure.Title}: {failure.Reason}")));

            var repeatedPartial = await service.DownloadAsync(
                new DownloadRequest(new Uri("https://smoke.test/partial?list=smoke-partial"), partialDestination, DownloadFormat.Mp3, 192),
                tools, progress, CancellationToken.None);
            Assert(repeatedPartial.WasPartial && repeatedPartial.Files.Count == 0 && repeatedPartial.ExistingFiles.Count == 1 &&
                   repeatedPartial.Failures.Count == 1,
                "Uma faixa existente não deve ocultar a falha real de outro item da playlist.");

            Console.WriteLine("Testando histórico local…");
            var history = new DownloadHistoryStore(Path.Combine(testRoot, "userdata"));
            await history.AddAsync(mp3Results.Concat(mp4Results));
            var entries = await history.ReadAsync();
            Assert(entries.Count == 4, "O histórico deveria conter os quatro arquivos concluídos.");
            Assert(entries.Count(entry => entry.Format == DownloadFormat.Mp4 && entry.VideoHeight == 320) == 2, "O histórico deve preservar a resolução MP4.");

            Console.WriteLine("Testando persistência das falhas de download…");
            var failureStore = new DownloadFailureStore(Path.Combine(testRoot, "userdata"));
            await failureStore.AddAsync(partialBatch.Failures);
            var persistedFailures = await failureStore.ReadAsync();
            Assert(persistedFailures.Count == 1 &&
                   persistedFailures[0].Title == partialBatch.Failures[0].Title &&
                   persistedFailures[0].Reason == partialBatch.Failures[0].Reason,
                "A aba de falhas deve poder reabrir os motivos armazenados localmente.");

            await history.ClearAsync();
            Assert((await history.ReadAsync()).Count == 0, "Limpar Histórico deve remover os downloads registrados.");
            await failureStore.ClearAsync();
            Assert((await failureStore.ReadAsync()).Count == 0, "Limpar Histórico deve remover os downloads não concluídos registrados.");

            Console.WriteLine("Testando playlist em que todos os itens falham…");
            var totalFailure = await CaptureFailureAsync(() => service.DownloadAsync(
                new DownloadRequest(new Uri("https://smoke.test/allfail?list=smoke-allfail"), Path.Combine(testRoot, "all-fail"),
                    DownloadFormat.Mp3, 192),
                tools, progress, CancellationToken.None));
            Assert(totalFailure.Failures.Count == 2 &&
                   totalFailure.Failures.All(failure => failure.Reason.Contains("indisponivel", StringComparison.OrdinalIgnoreCase)),
                "Uma playlist totalmente malsucedida deve preservar o motivo de cada item para a nova aba.");
            await failureStore.AddAsync(totalFailure.Failures);
            Assert((await failureStore.ReadAsync()).Count == 2,
                "O registro persistente deve incluir as falhas de cada item totalmente malsucedido.");

            Console.WriteLine("Testando proteção contra sobrescrita…");
            var originalHash = await FileHashAsync(mp3Results[0].FilePath);
            var duplicateBatch = await service.DownloadAsync(
                new DownloadRequest(new Uri("https://smoke.test/playlist-mp3?list=smoke-mp3"), destination, DownloadFormat.Mp3, 256),
                tools, progress, CancellationToken.None);
            Assert(duplicateBatch.Files.Count == 0 && duplicateBatch.ExistingFiles.Count == 2 &&
                   duplicateBatch.Failures.Count == 0 && !duplicateBatch.WasPartial,
                "Arquivos existentes devem ser informados com os caminhos reais, sem registrar uma falha.");
            Assert(originalHash == await FileHashAsync(mp3Results[0].FilePath), "Um download repetido não pode substituir um arquivo existente.");

            File.Delete(mp3Results[1].FilePath);
            var missingTrackBatch = await service.DownloadAsync(
                new DownloadRequest(new Uri("https://smoke.test/playlist-mp3?list=smoke-mp3"), destination, DownloadFormat.Mp3, 256),
                tools, progress, CancellationToken.None);
            Assert(missingTrackBatch.Files.Count == 1 && missingTrackBatch.ExistingFiles.Count == 1 &&
                   File.Exists(mp3Results[1].FilePath),
                "Uma playlist repetida deve repor faixas ausentes e preservar as que existem.");

            Console.WriteLine("Testando erro e cancelamento…");
            var failureDestination = Path.Combine(testRoot, "failure");
            Directory.CreateDirectory(failureDestination);
            await ExpectFailureAsync(() => service.DownloadAsync(
                new DownloadRequest(new Uri("https://smoke.test/fail"), failureDestination, DownloadFormat.Mp3, 192),
                tools, progress, CancellationToken.None), "Erro de teste da origem");
            Assert(!Directory.EnumerateDirectories(failureDestination, ".mp3local-*", SearchOption.TopDirectoryOnly).Any(), "Um erro precisa limpar a pasta temporária.");

            var cancelDestination = Path.Combine(testRoot, "cancel");
            Directory.CreateDirectory(cancelDestination);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
            try
            {
                await service.DownloadAsync(
                    new DownloadRequest(new Uri("https://smoke.test/slow"), cancelDestination, DownloadFormat.Mp3, 192),
                    tools, progress, cancellation.Token);
                throw new InvalidOperationException("A operação deveria ter sido cancelada.");
            }
            catch (OperationCanceledException) { }
            Assert(!Directory.EnumerateDirectories(cancelDestination, ".mp3local-*", SearchOption.TopDirectoryOnly).Any(), "O cancelamento precisa limpar a pasta temporária.");

            Console.WriteLine("Testando erro ao registrar um arquivo durante a leitura da saída…");
            var callbackDestination = Path.Combine(testRoot, "callback-failure");
            try
            {
                await service.DownloadAsync(
                    new DownloadRequest(new Uri("https://smoke.test/noisy"), callbackDestination, DownloadFormat.Mp3, 192),
                    tools, progress, CancellationToken.None,
                    _ => throw new InvalidOperationException("callback-test"))
                    .WaitAsync(TimeSpan.FromSeconds(10));
                throw new InvalidOperationException("Era esperada uma falha no callback.");
            }
            catch (InvalidOperationException exception) when (exception.Message == "callback-test") { }
            Assert(!Directory.EnumerateDirectories(callbackDestination, ".mp3local-*").Any(),
                "Uma falha no callback deve encerrar o processo e limpar os temporários.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MP3LD_TEST_AUDIO_SOURCE", null);
            Environment.SetEnvironmentVariable("MP3LD_TEST_VIDEO_SOURCE", null);
            Environment.SetEnvironmentVariable("MP3LD_TEST_FFMPEG", null);
            try { Directory.Delete(testRoot, recursive: true); }
            catch (IOException) { }
        }
    }

    private static async Task TestSequentialQueueAsync()
    {
        var queue = new SequentialTaskQueue<int>();
        var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var processed = new List<int>();
        var activeCount = 0;
        var maximumConcurrency = 0;

        async Task ProcessAsync(int item)
        {
            var active = Interlocked.Increment(ref activeCount);
            maximumConcurrency = Math.Max(maximumConcurrency, active);
            if (item == 1)
            {
                firstStarted.TrySetResult(true);
                await releaseFirst.Task;
            }
            processed.Add(item);
            Interlocked.Decrement(ref activeCount);
        }

        var first = queue.Enqueue(1, ProcessAsync);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = queue.Enqueue(2, ProcessAsync);
        var third = queue.Enqueue(3, ProcessAsync);
        Assert(queue.PendingCount == 2, "Novos pedidos devem permanecer na fila enquanto o primeiro está em execução.");
        Assert(!second.IsCompleted, "A fila não pode processar dois pedidos ao mesmo tempo.");
        Assert(queue.RemovePending(item => item == 2).SequenceEqual([2]), "Um pedido individual pendente deve poder ser removido.");

        releaseFirst.TrySetResult(true);
        await Task.WhenAll(first, third);
        try
        {
            await second;
            throw new InvalidOperationException("O pedido removido da fila deveria estar cancelado.");
        }
        catch (OperationCanceledException) { }
        Assert(processed.SequenceEqual([1, 3]), "A fila deve preservar a ordem dos pedidos que continuam pendentes.");
        Assert(maximumConcurrency == 1, "Os pedidos da fila devem ser processados estritamente em sequência.");

        var clearQueue = new SequentialTaskQueue<int>();
        var clearStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseClear = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clearFirst = clearQueue.Enqueue(1, async _ =>
        {
            clearStarted.TrySetResult(true);
            await releaseClear.Task;
        });
        await clearStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var clearSecond = clearQueue.Enqueue(2, _ => Task.CompletedTask);
        var clearThird = clearQueue.Enqueue(3, _ => Task.CompletedTask);
        Assert(clearQueue.ClearPending().SequenceEqual([2, 3]), "A fila deve permitir limpar todos os pedidos ainda pendentes.");
        releaseClear.TrySetResult(true);
        await clearFirst;
        try
        {
            await Task.WhenAll(clearSecond, clearThird);
            throw new InvalidOperationException("Os pedidos removidos ao limpar a fila deveriam estar cancelados.");
        }
        catch (OperationCanceledException) { }
    }

    private static void TestCompletedPathResolution(string testRoot)
    {
        var directory = Path.Combine(testRoot, "path-resolution");
        Directory.CreateDirectory(directory);
        var first = Path.Combine(directory, "Primeira música.mp3");
        File.WriteAllText(first, "fixture");
        var prefix = DownloadService.CompletedFilePrefix;
        Assert(DownloadService.TryResolveCompletedMp3Path(prefix + JsonSerializer.Serialize(first), directory, out var resolved) && resolved == first,
            "A confirmação JSON deve preservar espaços e acentos no caminho exato.");
        Assert(!DownloadService.TryResolveCompletedMp3Path(prefix + JsonSerializer.Serialize(Path.Combine(directory, "ausente.mp3")), directory, out _),
            "Um caminho ausente nunca deve selecionar outra música disponível.");
        Assert(!DownloadService.TryResolveCompletedMp3Path(prefix + JsonSerializer.Serialize("../fora.mp3"), directory, out _),
            "Uma confirmação não pode sair da pasta temporária.");
        Assert(!DownloadService.TryResolveCompletedMp3Path(first, directory, out _) &&
               !DownloadService.TryResolveCompletedMp3Path(prefix + "invalid-json", directory, out _),
            "Logs e confirmações inválidas não podem mover arquivos.");
    }

    private static async Task TestRealSequentialDownloadsAsync(string testRoot, string toolsDirectory)
    {
        Console.WriteLine("Testando downloads seguidos com yt-dlp e FFmpeg reais, por HTTP local…");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var media = await File.ReadAllBytesAsync(_audioSource);
        var server = ServeAsync();
        try
        {
            var tools = new ToolPaths(toolsDirectory, Path.Combine(toolsDirectory, "yt-dlp.exe"),
                _ffmpeg, _ffprobe, Path.Combine(toolsDirectory, "deno.exe"));
            var service = new DownloadService();
            var destination = Path.Combine(testRoot, "real-downloads com acentos á");
            var progress = new InlineProgress<DownloadStatus>();
            var firstRequest = new DownloadRequest(new Uri($"http://127.0.0.1:{port}/primeira.wav"), destination, DownloadFormat.Mp3, 192);
            var first = await service.DownloadAsync(firstRequest, tools, progress, timeout.Token);
            var second = await service.DownloadAsync(firstRequest with { Url = new Uri($"http://127.0.0.1:{port}/segunda.wav") }, tools, progress, timeout.Token);
            Assert(first.Files.Count == 1 && second.Files.Count == 1 && second.ExistingFiles.Count == 0 &&
                   first.Files[0].FilePath != second.Files[0].FilePath && File.Exists(first.Files[0].FilePath) && File.Exists(second.Files[0].FilePath),
                "Links diferentes devem salvar arquivos diferentes na mesma pasta em downloads seguidos.");
            var hash = await FileHashAsync(first.Files[0].FilePath);
            var repeated = await service.DownloadAsync(firstRequest, tools, progress, timeout.Token);
            Assert(repeated.Files.Count == 0 && repeated.ExistingFiles.SequenceEqual([first.Files[0].FilePath]) && repeated.Failures.Count == 0,
                "Somente o link repetido deve informar o arquivo exato já existente.");
            Assert(hash == await FileHashAsync(first.Files[0].FilePath), "O download real repetido deve preservar o original.");
            File.Delete(first.Files[0].FilePath);
            var restored = await service.DownloadAsync(firstRequest, tools, progress, timeout.Token);
            Assert(restored.Files.Count == 1 && File.Exists(first.Files[0].FilePath),
                "Remover o arquivo do destino deve permitir baixá-lo novamente, independentemente do histórico.");

            Console.WriteLine("Testando playlist de duas faixas com yt-dlp e FFmpeg reais…");
            var playlist = await service.DownloadAsync(
                new DownloadRequest(new Uri($"http://127.0.0.1:{port}/playlist.html?list=local"),
                    Path.Combine(testRoot, "real-playlist"), DownloadFormat.Mp3, 192),
                tools, progress, timeout.Token);
            Assert(playlist.Files.Count == 2 && !playlist.WasPartial && playlist.Files.All(result => File.Exists(result.FilePath)) &&
                   playlist.Files.Select(result => Path.GetDirectoryName(result.FilePath)).Distinct().Count() == 1,
                "Uma playlist real deve salvar ambas as faixas na mesma pasta, sem parar na primeira.");
        }
        finally
        {
            timeout.Cancel();
            listener.Stop();
            try { await server; }
            catch (OperationCanceledException) { }
        }

        async Task ServeAsync()
        {
            while (!timeout.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(timeout.Token);
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync(timeout.Token);
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(timeout.Token))) { }
                var isPlaylistPage = requestLine?.Contains("/playlist.html", StringComparison.Ordinal) == true;
                var body = isPlaylistPage
                    ? Encoding.UTF8.GetBytes("<html><head><title>Playlist local</title></head><body><audio controls src='/primeira.wav'></audio><audio controls src='/segunda.wav'></audio></body></html>")
                    : media;
                var contentType = isPlaylistPage ? "text/html; charset=utf-8" : "audio/wav";
                var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header, timeout.Token);
                if (requestLine?.StartsWith("HEAD ", StringComparison.Ordinal) != true)
                    await stream.WriteAsync(body, timeout.Token);
            }
        }
    }

    private static async Task CreateFixturesAsync()
    {
        await RunToolAsync(_ffmpeg,
            ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "sine=frequency=440:duration=3", "-c:a", "pcm_s16le", _audioSource]);
        await RunToolAsync(_ffmpeg,
            ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=30:duration=3", "-f", "lavfi", "-i", "sine=frequency=440:duration=3", "-shortest", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-f", "matroska", _videoSource]);
    }

    private static void TestDevelopmentToolResolution(string testRoot)
    {
        var developmentRoot = Path.Combine(testRoot, "development-root");
        var developmentBaseDirectory = Path.Combine(developmentRoot, "bin", "Release", "net10.0-windows");
        var developmentToolsDirectory = Path.Combine(developmentRoot, "tools");
        var localApplicationData = Path.Combine(testRoot, "local-app-data");
        Directory.CreateDirectory(developmentBaseDirectory);
        Directory.CreateDirectory(developmentToolsDirectory);
        File.WriteAllText(Path.Combine(developmentRoot, "MP3LocalDownloader.csproj"), string.Empty);

        foreach (var name in new[] { "deno.exe", "ffmpeg.exe", "ffprobe.exe", "yt-dlp.exe" })
            File.WriteAllText(Path.Combine(developmentToolsDirectory, name), string.Empty);

        var localToolsResult = PortableToolsBundle.ResolveDevelopmentApplicationDirectory(
            developmentBaseDirectory,
            localApplicationData);
        Assert(localToolsResult == developmentRoot, "Uma execução local deve preferir as ferramentas completas do repositório.");

        File.Delete(Path.Combine(developmentToolsDirectory, "deno.exe"));
        var cachedApplicationDirectory = Path.Combine(localApplicationData, "MP3LocalDownloader", "portable", "test-bundle");
        var cachedToolsDirectory = Path.Combine(cachedApplicationDirectory, "tools");
        Directory.CreateDirectory(cachedToolsDirectory);
        foreach (var name in new[] { "deno.exe", "ffmpeg.exe", "ffprobe.exe", "yt-dlp.exe" })
            File.WriteAllText(Path.Combine(cachedToolsDirectory, name), string.Empty);

        var cacheResult = PortableToolsBundle.ResolveDevelopmentApplicationDirectory(
            developmentBaseDirectory,
            localApplicationData);
        Assert(cacheResult == cachedApplicationDirectory, "Sem ferramentas completas no repositório, a execução local deve usar o pacote portátil extraído.");

        var missingToolsResult = PortableToolsBundle.ResolveDevelopmentApplicationDirectory(
            developmentBaseDirectory,
            Path.Combine(testRoot, "empty-local-app-data"));
        Assert(missingToolsResult == developmentRoot, "Sem cache, a resolução deve manter a raiz do projeto para produzir um erro acionável.");
    }

    private static async Task<int> RunFakeYtDlpAsync(string[] args)
    {
        if (args.Contains("--version", StringComparer.Ordinal))
        {
            Console.WriteLine("smoke-fake 1.0");
            return 0;
        }
        var outputIndex = Array.IndexOf(args, "--output");
        if (outputIndex < 0 || outputIndex + 1 >= args.Length)
            return 21;

        var url = args.LastOrDefault() ?? string.Empty;
        Uri.TryCreate(url, UriKind.Absolute, out var sourceUrl);
        var query = sourceUrl?.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var playlistId = query
            .Select(parameter => parameter.Split('=', 2))
            .Where(parts => string.Equals(Uri.UnescapeDataString(parts[0]), "list", StringComparison.OrdinalIgnoreCase))
            .Select(parts => parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty)
            .FirstOrDefault();
        var containsPlaylistParameter = !string.IsNullOrEmpty(playlistId);
        var containsVideoParameter = query
                                        .Select(parameter => parameter.Split('=', 2)[0])
                                        .Any(parameter => string.Equals(Uri.UnescapeDataString(parameter), "v", StringComparison.OrdinalIgnoreCase)) ||
                                    string.Equals(sourceUrl?.Host, "youtu.be", StringComparison.OrdinalIgnoreCase) &&
                                    sourceUrl?.AbsolutePath.Trim('/').Length > 0;
        var hasPlaylistOption = args.Contains("--yes-playlist", StringComparer.Ordinal);
        var hasNoPlaylistOption = args.Contains("--no-playlist", StringComparer.Ordinal);
        if (hasPlaylistOption && hasNoPlaylistOption ||
            containsPlaylistParameter && !hasPlaylistOption && !hasNoPlaylistOption ||
            containsPlaylistParameter && !containsVideoParameter && !hasPlaylistOption)
        {
            Console.Error.WriteLine("The application did not choose playlist behavior based on the URL.");
            return 22;
        }
        var outputTemplate = args[outputIndex + 1];
        var expectSingleVideo = containsVideoParameter && !hasPlaylistOption;
        if (expectSingleVideo
                ? outputTemplate.Contains("%(playlist|.)s", StringComparison.Ordinal)
                : !outputTemplate.Contains("%(playlist|.)s", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("The application did not choose the correct output folder template.");
            return 21;
        }
        if (url.Contains("/fail", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("ERROR: Erro de teste da origem");
            return 1;
        }
        var partial = url.Contains("/partial", StringComparison.Ordinal);
        var failAll = url.Contains("/allfail", StringComparison.Ordinal);
        if (url.Contains("/slow", StringComparison.Ordinal))
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            return 0;
        }

        var outputDirectory = hasPlaylistOption
            ? Path.Combine(Environment.CurrentDirectory, "Playlist de teste")
            : Environment.CurrentDirectory;
        Directory.CreateDirectory(outputDirectory);
        if (args.Contains("--extract-audio", StringComparer.Ordinal))
        {
            var audioSource = Environment.GetEnvironmentVariable("MP3LD_TEST_AUDIO_SOURCE")!;
            var ffmpeg = Environment.GetEnvironmentVariable("MP3LD_TEST_FFMPEG")!;
            var qualityIndex = Array.IndexOf(args, "--audio-quality");
            var bitrate = args[qualityIndex + 1];
            var names = containsVideoParameter && !hasPlaylistOption
                ? new[] { "01 - Faixa teste.mp3" }
                : new[] { "01 - Faixa teste.mp3", "02 - Outra faixa.mp3" };
            for (var index = 0; index < names.Length; index++)
            {
                Console.Error.WriteLine($"[download] Downloading item {index + 1} of {names.Length}");
                var output = Path.Combine(outputDirectory, names[index]);
                Console.Error.WriteLine($"[ExtractAudio] Destination: {output}");
                if (failAll || partial && index == 1)
                {
                    Console.Error.WriteLine($"ERROR: O item {index + 1} esta indisponivel nesta origem.");
                    continue;
                }

                await RunToolAsync(ffmpeg, ["-hide_banner", "-loglevel", "error", "-y", "-i", audioSource, "-c:a", "libmp3lame", "-b:a", bitrate, output]);
                Console.WriteLine(DownloadService.CompletedFilePrefix + JsonSerializer.Serialize(output));
                if (url.Contains("/noisy", StringComparison.Ordinal))
                    for (var line = 0; line < 100000; line++)
                        Console.WriteLine("[download] " + new string('x', 256));
                Console.Error.WriteLine($"[download] 100.0% of {names[index]}");
            }
        }
        else
        {
            var formatIndex = Array.IndexOf(args, "--format");
            if (formatIndex < 0 || !args[formatIndex + 1].Contains("height<=320", StringComparison.Ordinal))
            {
                Console.Error.WriteLine("The application did not limit video resolution before downloading.");
                return 23;
            }
            var videoSource = Environment.GetEnvironmentVariable("MP3LD_TEST_VIDEO_SOURCE")!;
            var names = new[] { "01 - Vídeo teste.mkv", "02 - Outro vídeo.mkv" };
            for (var index = 0; index < names.Length; index++)
            {
                Console.Error.WriteLine($"[download] Downloading item {index + 1} of {names.Length}");
                var output = Path.Combine(outputDirectory, names[index]);
                Console.Error.WriteLine($"[download] Destination: {output}");
                File.Copy(videoSource, output);
                Console.WriteLine(output);
                Console.Error.WriteLine($"[download] 100.0% of {names[index]}");
            }
        }
        return 0;
    }

    private static async Task<long> ProbeBitrateAsync(string ffprobe, string path, bool audio)
    {
        var selection = audio ? "a:0" : "v:0";
        var output = await RunToolAsync(ffprobe,
            ["-v", "error", "-select_streams", selection, "-show_entries", "stream=bit_rate", "-of", "default=noprint_wrappers=1:nokey=1", path]);
        return long.Parse(output.Trim(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<string> ProbeVideoCodecAsync(string ffprobe, string path)
    {
        return (await RunToolAsync(ffprobe,
            ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=codec_name", "-of", "default=noprint_wrappers=1:nokey=1", path])).Trim();
    }

    private static async Task<(int Width, int Height)> ProbeVideoDimensionsAsync(string ffprobe, string path)
    {
        var dimensions = (await RunToolAsync(ffprobe,
            ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=s=x:p=0", path])).Trim().Split('x');
        return (
            int.Parse(dimensions[0], System.Globalization.CultureInfo.InvariantCulture),
            int.Parse(dimensions[1], System.Globalization.CultureInfo.InvariantCulture));
    }

    private static async Task<string> RunToolAsync(string executable, IEnumerable<string> arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        foreach (var argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);
        if (!process.Start())
            throw new InvalidOperationException($"Não foi possível iniciar {Path.GetFileName(executable)}.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await Task.WhenAll(stdout, stderr);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(executable)} retornou {process.ExitCode}: {stderr.Result}");
        return stdout.Result;
    }

    private static async Task<string> FileHashAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream));
    }

    private static async Task ExpectFailureAsync(Func<Task> operation, string expectedMessage)
    {
        try
        {
            await operation();
        }
        catch (DownloadFailedException ex) when (ex.Message.Contains(expectedMessage, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        throw new InvalidOperationException($"Esperava-se uma falha contendo: {expectedMessage}");
    }

    private static async Task<DownloadFailedException> CaptureFailureAsync(Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (DownloadFailedException exception)
        {
            return exception;
        }
        throw new InvalidOperationException("Esperava-se que o lote inteiro falhasse.");
    }

    private static string FindRepositoryRoot()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "MP3LocalDownloader.csproj")))
                return current.FullName;
        throw new DirectoryNotFoundException("Não foi possível encontrar a pasta raiz do repositório.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class InlineProgress<T> : IProgress<T>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<T> _items = new();
        public IReadOnlyCollection<T> Items => _items.ToArray();
        public void Report(T value) => _items.Enqueue(value);
        public void Clear()
        {
            while (_items.TryDequeue(out _)) { }
        }
    }
}
