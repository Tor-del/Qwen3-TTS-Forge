using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using static QwenTtsStudio.Localization;

namespace QwenTtsStudio;

public sealed partial class MainWindow
{
    private string? recordingExampleLanguage;

    private async void OpenVoiceRecordingExample(object sender, RoutedEventArgs args)
    {
        if (!IsRawVoiceDraft || closed || microphoneChanged is not null) return;
        var choices = LanguageItems().Where(item => !Equals(item.Tag, "Auto")).ToArray();
        var language = new ComboBox
        {
            Header = L("VoiceRecordingLanguage"), ItemsSource = choices,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedItem = choices.First(item => Equals(item.Tag, recordingExampleLanguage ??
                (Localization.Language == "ru-RU" ? "Russian" : "English")))
        };
        AutomationProperties.SetAutomationId(language, "RecordingExampleLanguage");
        var text = new TextBlock
        {
            FontSize = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
            Text = RecordingExample((string)((ComboBoxItem)language.SelectedItem).Tag)
        };
        AutomationProperties.SetAutomationId(text, "RecordingExampleText");
        var reading = new ScrollViewer
        {
            Content = text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsVerticalScrollChainingEnabled = false
        };
        AutomationProperties.SetAutomationId(reading, "RecordingExampleScroll");
        text.AddHandler(UIElement.PointerWheelChangedEvent,
            new PointerEventHandler((_, wheel) => ScrollWheel(reading, wheel)), true);
        language.SelectionChanged += (_, _) =>
        {
            if (language.SelectedItem is not ComboBoxItem { Tag: string selected }) return;
            recordingExampleLanguage = selected;
            text.Text = RecordingExample(selected);
            reading.ChangeView(null, 0, null, disableAnimation: true);
        };
        var start = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { new FontIcon { Glyph = "\uE720", FontSize = 16 }, new TextBlock { Text = L("RecordingExampleStart") } }
            },
            VerticalAlignment = VerticalAlignment.Bottom
        };
        AutomationProperties.SetAutomationId(start, "RecordingExampleStart");
        AutomationProperties.SetName(start, L("RecordingExampleStart"));
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(status, "RecordingExampleStatus");
        var controls = new Grid { ColumnSpacing = 12, Children = { language, start } };
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(start, 1);
        var layout = new StackPanel
        {
            Spacing = 12, Children = { controls, status, reading }
        };
        var root = WindowRoot.XamlRoot;
        var dialog = new ContentDialog
        {
            Title = L("VoiceRecordingExampleTitle"), Content = layout, XamlRoot = root,
            RequestedTheme = WindowRoot.RequestedTheme, CloseButtonText = L("CloseRecordingExample"),
            PrimaryButtonText = L("RecordingExampleFinish"), DefaultButton = ContentDialogButton.Primary
        };
        dialog.Resources["ContentDialogMaxWidth"] = 780d;
        dialog.Resources["ContentDialogMaxHeight"] = 850d;
        AutomationProperties.SetAutomationId(dialog, "RecordingExampleDialog");
        string? exampleDraftPath = null;
        string? recordedPassage = null;
        bool SavedSample() => exampleDraftPath is not null && microphoneSamplePath == exampleDraftPath;

        void SizePassage()
        {
            layout.Width = Math.Clamp(root.Size.Width - 92, 0, 724);
            reading.MaxHeight = Math.Clamp(root.Size.Height - 244, 36, 560);
        }

        void UpdateRecording()
        {
            if (microphoneDraft is { } draft && exampleDraftPath != draft.Path)
            {
                exampleDraftPath = draft.Path;
                recordedPassage = text.Text;
            }
            var saved = SavedSample();
            var recording = microphone is not null;
            start.IsEnabled = language.IsEnabled = !MicrophoneBusy && !saved;
            dialog.IsPrimaryButtonEnabled = !changingMicrophone && (recording || saved);
            var message = changingMicrophone ? L(recording ? "RecordingExampleSaving" : "RecordingExampleStarting")
                : recording ? L("MicrophoneRecording", ClockTime(micClock.Elapsed))
                : saved ? L("RecordingExampleCaptured", ClockTime(micClock.Elapsed))
                : microphoneError ?? L("VoiceRecordingExampleHint");
            if (status.Text != message) status.Text = message;
        }

        start.Click += async (_, _) =>
        {
            if (!MicrophoneBusy && !closed && IsRawVoiceDraft)
                await StartMicrophone();
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                args.Cancel = true;
                if (microphone is not null) await StopMicrophone(keepSample: true);
                if (!closed && SavedSample() && recordedPassage is not null)
                {
                    VoiceTranscript.Text = recordedPassage;
                    args.Cancel = false;
                }
            }
            finally { deferral.Complete(); }
        };
        void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => SizePassage();
        microphoneError = null;
        microphoneChanged = UpdateRecording;
        root.Changed += RootChanged;
        try
        {
            SizePassage();
            UpdateRecording();
            await dialog.ShowAsync();
        }
        finally
        {
            microphoneChanged = null;
            root.Changed -= RootChanged;
        }
    }

    private static string RecordingExample(string language) => language switch
    {
        "Russian" => """
            Утром я вышел из дома чуть раньше обычного. Ночью прошёл дождь, и на каменных ступенях ещё блестели капли. У соседней пекарни стоял велосипед с синей корзиной, а из открытой двери пахло свежим хлебом. Я купил две булочки и пошёл к реке, где над водой кружили чайки.

            На мосту меня остановила женщина с картой и спросила, где находится старая башня. «Видите красную крышу за деревьями? — сказал я. — Вам нужно пройти до площади и повернуть налево». Она улыбнулась, сложила карту и поблагодарила меня.

            Дальше тропа становилась уже. Я сел на скамейку, открыл бумажный пакет и прислушался. Сначала казалось, что вокруг совсем тихо. Потом я различил плеск воды, шаги на мосту и звон чашек в кафе на другом берегу. До встречи оставалось десять минут. Я решил немного посидеть.
            """,
        "Chinese" => """
            今天早上，我比平时早一点出门。夜里下过雨，石阶上还留着一颗颗发亮的水珠。隔壁面包店门口停着一辆自行车，车把上挂着一个蓝色的篮子。店门开着，刚出炉的面包香飘到了街上。我买了两个小面包，沿着安静的街道慢慢走向河边。

            走到桥上，一位拿着地图的女士问我，旧钟楼怎么走。我指着远处说：“您看到树后面的红屋顶了吗？一直走到广场，然后往左拐，就能看到钟楼的入口。”她笑着道了谢，把地图折好，放进外套口袋里。

            过了桥，小路越来越窄。我找了一张长椅坐下，打开纸袋，听了一会儿。起初，四周好像很安静。后来，我听见河水拍打岸边的声音、桥上的脚步声，还有对岸咖啡馆里杯子轻轻碰撞的声音。离约好的时间还有十分钟，我决定在这里多坐一会儿。
            """,
        "Japanese" => """
            今朝は、いつもより少し早く家を出ました。夜のうちに雨が降ったので、石の階段にはまだ水滴が光っていました。近所のパン屋の前には、青いかごが付いた自転車が止まっています。開いた扉から焼きたてのパンの香りがして、つい小さなパンを二つ買いました。それから、静かな通りを抜けて川へ向かいました。

            橋の上で、地図を持った女性に声をかけられました。「古い時計台はどちらですか？」と聞かれたので、木の向こうを指さしました。「あの赤い屋根が見えますか？　広場まで行って左に曲がると、入り口が見つかりますよ」。女性は笑顔でお礼を言い、地図をたたみました。

            橋を渡ると、道は少しずつ細くなりました。私はベンチに腰を下ろして、紙袋を開けました。耳を澄ますと、水の音や橋を渡る足音が聞こえます。向こう岸の喫茶店では、カップが触れ合う小さな音がしました。待ち合わせまでは、あと十分。私はもう少し、そこに座っていることにしました。
            """,
        "Korean" => """
            오늘 아침에는 평소보다 조금 일찍 집을 나섰습니다. 밤새 비가 내려서 돌계단 위에는 아직 물방울이 반짝이고 있었습니다. 동네 빵집 앞에는 파란 바구니가 달린 자전거가 서 있었습니다. 열린 문에서 갓 구운 빵 냄새가 흘러나와 작은 빵을 두 개 샀습니다. 그리고 조용한 골목을 지나 강가로 걸어갔습니다.

            다리 위에서 지도를 들고 있던 분이 오래된 시계탑이 어디에 있는지 물었습니다. 저는 나무 너머를 가리키며 말했습니다. “저기 빨간 지붕이 보이세요? 광장까지 가서 왼쪽으로 돌면 입구가 나올 거예요.” 그분은 웃으며 고맙다고 말하고 지도를 접었습니다.

            다리를 건너자 길이 조금씩 좁아졌습니다. 저는 벤치에 앉아 종이봉투를 열고 잠시 귀를 기울였습니다. 처음에는 아주 조용한 줄 알았습니다. 그런데 물이 강둑에 부딪히는 소리와 다리 위를 걷는 발소리가 들렸습니다. 맞은편 카페에서는 찻잔이 가볍게 부딪히는 소리도 났습니다. 약속까지는 아직 십 분이 남았습니다. 저는 거기서 조금 더 쉬기로 했습니다.
            """,
        "German" => """
            Heute Morgen ging ich etwas früher als sonst aus dem Haus. In der Nacht hatte es geregnet, und auf den Steinstufen glitzerten noch kleine Tropfen. Vor der Bäckerei stand ein Fahrrad mit einem blauen Korb. Aus der offenen Tür duftete es nach frischem Brot. Ich kaufte zwei Brötchen und machte mich auf den Weg zum Fluss.

            Auf der Brücke fragte mich eine Frau mit einem Stadtplan nach dem alten Uhrturm. „Sehen Sie das rote Dach hinter den Bäumen? Gehen Sie bis zum Platz und biegen Sie dort links ab.“ Sie lächelte, bedankte sich und faltete den Plan zusammen.

            Hinter der Brücke wurde der Weg schmaler. Ich setzte mich auf eine Bank, öffnete die Papiertüte und hörte eine Weile zu. Ich konnte die Schritte auf der Brücke hören und das leise Klirren der Tassen im Café am anderen Ufer. Bis zu meinem Treffen hatte ich noch zehn Minuten.
            """,
        "French" => """
            Ce matin, je suis sorti de chez moi un peu plus tôt que d’habitude. Il avait plu pendant la nuit, et des gouttes brillaient encore sur les marches. Devant la boulangerie, un vélo portait un panier bleu. La porte était ouverte et la rue sentait le pain frais. J’ai acheté deux petits pains avant de descendre vers la rivière.

            Sur le pont, une femme m’a demandé où se trouvait la vieille tour de l’horloge. « Vous voyez le toit rouge derrière les arbres ? Continuez jusqu’à la place, puis tournez à gauche. » Elle a souri, m’a remercié et a replié son plan.

            De l’autre côté du pont, le chemin devenait plus étroit. Je me suis assis sur un banc et j’ai ouvert mon sac en papier. On entendait l’eau contre la rive et les tasses du café d’en face. Il me restait dix minutes avant mon rendez-vous.
            """,
        "Portuguese" => """
            Hoje de manhã saí de casa um pouco mais cedo do que de costume. Tinha chovido durante a noite, e ainda havia gotas brilhando nos degraus de pedra. Em frente à padaria, vi uma bicicleta com um cesto azul. A porta estava aberta e a rua cheirava a pão fresco. Comprei dois pães e segui a pé até o rio.

            Na ponte, uma mulher me perguntou onde ficava a antiga torre do relógio. “Está vendo aquele telhado vermelho atrás das árvores? Siga até a praça e vire à esquerda.” Ela sorriu, agradeceu e dobrou o mapa.

            Depois da ponte, o caminho ficou mais estreito. Sentei num banco, abri o saco de papel e fiquei ouvindo. Dava para escutar a água batendo na margem e o som das xícaras no café do outro lado. Faltavam dez minutos para o meu encontro, então resolvi ficar ali mais um pouco.
            """,
        "Spanish" => """
            Esta mañana salí de casa un poco antes de lo habitual. Había llovido durante la noche y todavía brillaban unas gotas en los escalones de piedra. Frente a la panadería había una bicicleta con una cesta azul. La puerta estaba abierta y la calle olía a pan recién hecho. Compré dos panecillos y bajé caminando hasta el río.

            En el puente, una mujer me preguntó dónde estaba la antigua torre del reloj. «¿Ve aquel tejado rojo detrás de los árboles? Siga hasta la plaza y gire a la izquierda». Sonrió, me dio las gracias y dobló el mapa.

            Al cruzar el puente, el camino se hizo más estrecho. Me senté en un banco, abrí la bolsa de papel y me quedé escuchando. Se oía el agua contra la orilla y el ruido de las tazas en el café de enfrente. Aún faltaban diez minutos para mi cita.
            """,
        "Italian" => """
            Stamattina sono uscito di casa un po’ prima del solito. Durante la notte aveva piovuto e sui gradini di pietra brillavano ancora alcune gocce. Davanti al forno c’era una bicicletta con un cestino blu. La porta era aperta e nella strada si sentiva il profumo del pane appena sfornato. Ho comprato due panini e mi sono incamminato verso il fiume.

            Sul ponte, una signora mi ha chiesto dove si trovasse la vecchia torre dell’orologio. «Vede quel tetto rosso dietro gli alberi? Vada fino alla piazza e poi giri a sinistra». Mi ha sorriso, mi ha ringraziato e ha ripiegato la mappa.

            Oltre il ponte il sentiero si faceva più stretto. Mi sono seduto su una panchina e ho aperto il sacchetto di carta. Si sentiva l’acqua sulla riva e il rumore delle tazze nel bar di fronte. Mancavano ancora dieci minuti all’appuntamento.
            """,
        _ => """
            This morning I left home a little earlier than usual. It had rained overnight, and drops of water still shone on the stone steps. A bicycle with a blue basket stood outside the bakery. The door was open, and I could smell fresh bread from the street. I bought two rolls and walked down to the river.

            On the bridge, a woman with a map asked me where to find the old clock tower. “Can you see the red roof beyond the trees? Go as far as the square, then turn left.” She smiled, thanked me, and folded her map.

            Beyond the bridge, the path grew narrower. I sat on a bench, opened my paper bag, and listened. I could hear the water at the riverbank and the clink of cups in the café across the river. I still had ten minutes before my appointment.
            """
    };
}
