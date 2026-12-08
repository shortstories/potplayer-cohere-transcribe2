/*
	Real-time subtitle translator for PotPlayer using any OpenAI-compatible API
	Supports LAN LLM servers (Ollama, LM Studio, vLLM, llama-server, etc.) and cloud APIs.
*/

array<string> LangTable =
{
	"",
	"Albanian",
	"Arabic",
	"Armenian",
	"Azerbaijani",
	"Basque",
	"Belarusian",
	"Bengali",
	"Bosnian",
	"Brazilian Portuguese",
	"Bulgarian",
	"Cantonese",
	"Catalan",
	"Chinese",
	"Croatian",
	"Czech",
	"Danish",
	"Dutch",
	"English",
	"Estonian",
	"Finnish",
	"French",
	"Galician",
	"Georgian",
	"German",
	"Greek",
	"Gujarati",
	"Hebrew",
	"Hindi",
	"Hungarian",
	"Indonesian",
	"Irish",
	"Italian",
	"Japanese",
	"Kannada",
	"Kazakh",
	"Korean",
	"Latvian",
	"Lithuanian",
	"Macedonian",
	"Malay",
	"Mandarin Chinese",
	"Marathi",
	"Mongolian",
	"Nepali",
	"Norwegian",
	"Persian",
	"Polish",
	"Portuguese",
	"Punjabi",
	"Romanian",
	"Russian",
	"Serbian",
	"Slovak",
	"Slovenian",
	"Spanish",
	"Swedish",
	"Tamil",
	"Telugu",
	"Thai",
	"Turkish",
	"Ukrainian",
	"Urdu",
	"Uzbek",
	"Vietnamese",
	"Welsh"
};

string UserAgent = "PotPlayer-OpenAI-Compatible-Translate/1.2";
string g_server_input = "";
string g_chat_url = "";
string g_models_url = "";
string g_model = "";
string g_api_key = "";
bool g_disable_thinking = true;
bool g_ctk_supported = true;

dictionary g_cache;
int g_cache_count = 0;
array<string> g_context;

void ClearCache()
{
	dictionary empty;
	g_cache = empty;
	g_cache_count = 0;
}

string JoinPath(const string &in dir, const string &in file)
{
	if (dir.empty()) return file;
	string d = dir;
	if (d.Right(1) != "\\" && d.Right(1) != "/") d += "\\";
	return d + file;
}

bool TryLoadIniFile(const string &in path)
{
	uintptr fp = HostFileOpen(path);
	if (fp == 0) return false;

	int len = int(HostFileLength(fp));
	string content = "";
	if (len > 0 && len < 65536)
	{
		content = HostFileRead(fp, len);
	}
	HostFileClose(fp);

	if (content.empty()) return false;
	content.replace("\r", "");

	string iniUrl = "";
	string iniModel = "";
	string iniKey = "";
	string iniDisableThink = "";

	int pos = 0;
	int total = content.length();
	while (pos < total)
	{
		int nl = content.findFirst("\n", pos);
		string line = (nl < 0) ? content.substr(pos) : content.substr(pos, nl - pos);
		pos = (nl < 0) ? total : nl + 1;

		line.Trim();
		if (line.empty() || line.Left(1) == "#" || line.Left(1) == ";") continue;

		int eq = line.findFirst("=", 0);
		if (eq <= 0) continue;
		string k = line.Left(eq);
		string v = line.substr(eq + 1);
		k.Trim();
		k.MakeLower();
		v.Trim();

		if (k == "url") iniUrl = v;
		else if (k == "model") iniModel = v;
		else if (k == "api_key") iniKey = v;
		else if (k == "disable_thinking") iniDisableThink = v;
	}

	if (iniUrl.empty()) return false;

	if (!iniDisableThink.empty())
	{
		iniDisableThink.MakeLower();
		g_disable_thinking = (iniDisableThink == "true" || iniDisableThink == "1" || iniDisableThink == "yes");
	}

	string combined = iniUrl;
	if (!iniModel.empty()) combined += " | " + iniModel;
	ParseServerConfig(combined, iniKey);
	return !g_chat_url.empty();
}

void LoadLocalIniFallback()
{
	string cfgDir = HostGetConfigFolder();
	if (!cfgDir.empty() && TryLoadIniFile(JoinPath(cfgDir, "openai-translate.ini"))) return;
	TryLoadIniFile("C:\\ProgramData\\PotPlayerCohereTranscribe2\\openai-translate.ini");
}

void OnInitialize()
{
	string savedInput = HostLoadString("oai_server_input", "");
	string savedKey = HostLoadString("oai_api_key", "");
	if (!savedInput.empty())
	{
		ParseServerConfig(savedInput, savedKey);
	}
	else
	{
		LoadLocalIniFallback();
	}
}

void OnFinalize()
{
	ClearCache();
	g_context.resize(0);
}

string GetTitle()
{
	return "{$CP949=OpenAI 호환 번역 (LAN/LLM)$}{$CP950=OpenAI 相容翻譯 (LAN/LLM)$}{$CP0=OpenAI Compatible Translate (LAN/LLM)$}";
}

string GetVersion()
{
	return "1.2";
}

string GetDesc()
{
	return "https://github.com/shortstories/potplayer-cohere-transcribe2";
}

string GetLoginTitle()
{
	return "{$CP949=OpenAI 호환 서버 설정$}{$CP950=OpenAI 相容伺服器設定$}{$CP0=OpenAI-Compatible Server Setup$}";
}

string GetLoginDesc()
{
	return "{$CP949=예: http://192.168.0.10:11434/v1 | qwen2.5:14b (모델명 생략 시 /v1/models 자동 감지, 로컬 서버는 API 키 생략 가능)$}"
	     + "{$CP0=Format: http://192.168.0.10:11434/v1 | model-name (omit model to auto-detect via /v1/models; API key optional for LAN)$}";
}

string GetUserText()
{
	return "{$CP949=서버 URL | 모델명:$}{$CP0=Server URL | Model:$}";
}

string GetPasswordText()
{
	return "{$CP949=API 키 (선택):$}{$CP0=API Key (optional):$}";
}

void ParseServerConfig(const string &in userInput, const string &in passInput)
{
	g_server_input = userInput;
	g_server_input.Trim();
	g_api_key = passInput;
	g_api_key.Trim();

	string urlPart = g_server_input;
	string modelPart = "";

	int sep = g_server_input.findFirst("|", 0);
	if (sep >= 0)
	{
		urlPart = g_server_input.substr(0, sep);
		modelPart = g_server_input.substr(sep + 1);
		urlPart.Trim();
		modelPart.Trim();
	}

	if (!urlPart.empty() && urlPart.findFirst("http://", 0) != 0 && urlPart.findFirst("https://", 0) != 0)
	{
		urlPart = "http://" + urlPart;
	}

	while (!urlPart.empty() && urlPart.Right(1) == "/")
	{
		urlPart = urlPart.Left(urlPart.length() - 1);
	}

	if (urlPart.empty())
	{
		g_chat_url = "";
		g_models_url = "";
	}
	else if (urlPart.length() > 17 && urlPart.Right(17) == "/chat/completions")
	{
		g_chat_url = urlPart;
		g_models_url = urlPart.Left(urlPart.length() - 17) + "/models";
	}
	else if (urlPart.length() >= 3 && urlPart.Right(3) == "/v1")
	{
		g_chat_url = urlPart + "/chat/completions";
		g_models_url = urlPart + "/models";
	}
	else
	{
		g_chat_url = urlPart + "/v1/chat/completions";
		g_models_url = urlPart + "/v1/models";
	}

	g_model = modelPart;
}

string ServerLogin(string User, string Pass)
{
	ParseServerConfig(User, Pass);
	if (g_chat_url.empty()) return "fail";

	HostSaveString("oai_server_input", g_server_input);
	HostSaveString("oai_api_key", g_api_key);
	ClearCache();
	g_context.resize(0);

	if (g_model.empty())
	{
		AutoDetectModel();
	}

	return "200 ok";
}

void ServerLogout()
{
	g_server_input = "";
	g_chat_url = "";
	g_models_url = "";
	g_model = "";
	g_api_key = "";
	ClearCache();
	g_context.resize(0);
	HostSaveString("oai_server_input", "");
	HostSaveString("oai_api_key", "");
}

array<string> GetSrcLangs()
{
	array<string> ret = LangTable;
	return ret;
}

array<string> GetDstLangs()
{
	array<string> ret = LangTable;
	ret.erase(0);
	return ret;
}

string BuildAuthHeaders()
{
	string header = "Content-Type: application/json\r\nAccept: application/json\r\n";
	if (!g_api_key.empty())
	{
		header += "Authorization: Bearer " + g_api_key + "\r\n";
	}
	return header;
}

void AutoDetectModel()
{
	if (g_models_url.empty()) return;

	uintptr http = HostOpenHTTP(g_models_url, UserAgent, BuildAuthHeaders(), "");
	if (http != 0)
	{
		string json = HostGetContentHTTP(http);
		HostCloseHTTP(http);

		JsonReader Reader;
		JsonValue Root;
		if (Reader.parse(json, Root) && Root.isObject())
		{
			JsonValue data = Root["data"];
			if (data.isArray() && data.size() > 0)
			{
				JsonValue first = data[0];
				if (first.isObject())
				{
					JsonValue id = first["id"];
					if (id.isString())
					{
						g_model = id.asString();
						g_model.Trim();
					}
				}
			}
		}
	}
}

string JsonEscape(const string &in s)
{
	string res = s;
	res.replace("\\", "\\\\");
	res.replace("\"", "\\\"");
	res.replace("\r", "");
	res.replace("\n", "\\n");
	res.replace("\t", "\\t");
	return res;
}

string StripThinkBlocks(const string &in text)
{
	string s = text;
	while (true)
	{
		int startIdx = s.findFirst("<think>", 0);
		if (startIdx < 0) break;
		int endIdx = s.findFirst("</think>", startIdx + 7);
		if (endIdx < 0)
		{
			s = s.Left(startIdx);
			break;
		}
		s = s.Left(startIdx) + s.substr(endIdx + 8);
	}
	return s;
}

string FindContentFallback(JsonValue node)
{
	if (node.isObject())
	{
		JsonValue content = node["content"];
		if (content.isString()) return content.asString();

		array<string> keys = node.getKeys();
		for (int i = 0, len = keys.size(); i < len; i++)
		{
			string ret = FindContentFallback(node[keys[i]]);
			if (!ret.empty()) return ret;
		}
	}
	else if (node.isArray())
	{
		for (int i = 0, len = node.size(); i < len; i++)
		{
			string ret = FindContentFallback(node[i]);
			if (!ret.empty()) return ret;
		}
	}
	return "";
}

string ExtractContent(JsonValue Root)
{
	JsonValue choices = Root["choices"];
	if (choices.isArray() && choices.size() > 0)
	{
		JsonValue first = choices[0];
		if (first.isObject())
		{
			JsonValue msg = first["message"];
			if (msg.isObject())
			{
				JsonValue content = msg["content"];
				if (content.isString()) return content.asString();
			}
			JsonValue text = first["text"];
			if (text.isString()) return text.asString();
		}
	}
	return FindContentFallback(Root);
}

void PushContext(const string &in srcLine, const string &in dstLine)
{
	string compactSrc = srcLine;
	compactSrc.replace("\r", "");
	compactSrc.replace("\n", " ");
	compactSrc.Trim();

	string compactDst = dstLine;
	compactDst.replace("\r", "");
	compactDst.replace("\n", " ");
	compactDst.Trim();

	if (compactSrc.empty() || compactDst.empty()) return;

	g_context.insertLast(compactSrc + " => " + compactDst);
	while (g_context.size() > 4)
	{
		g_context.erase(0);
	}
}

string SendChatCompletion(const string &in sysPrompt, const string &in userText, bool withNoThink)
{
	string modelPart = g_model.empty() ? "" : "\"model\":\"" + JsonEscape(g_model) + "\",";
	string ctkPart = withNoThink ? "\"chat_template_kwargs\":{\"enable_thinking\":false}," : "";
	string postData = "{"
		+ modelPart
		+ ctkPart
		+ "\"temperature\":0.1,"
		+ "\"stream\":false,"
		+ "\"messages\":["
		+ "{\"role\":\"system\",\"content\":\"" + JsonEscape(sysPrompt) + "\"},"
		+ "{\"role\":\"user\",\"content\":\"" + JsonEscape(userText) + "\"}"
		+ "]}";

	string ret = "";
	uintptr http = HostOpenHTTP(g_chat_url, UserAgent, BuildAuthHeaders(), postData);
	if (http != 0)
	{
		string json = HostGetContentHTTP(http);
		HostCloseHTTP(http);

		JsonReader Reader;
		JsonValue Root;
		if (Reader.parse(json, Root) && Root.isObject())
		{
			ret = ExtractContent(Root);
			if (!ret.empty())
			{
				ret = StripThinkBlocks(ret);
				ret.replace("\r", "");
				ret.replace("<br/>", "\n");
				ret.replace("<br />", "\n");
				ret.replace("<br  />", "\n");
				ret.replace("\n\n", "\n");
				ret.Trim();
				ret = HostRegExpRemove(ret, "^(Here is|Here's|Translation:)[^:\\n]*:\\s*");
				ret.Trim();
			}
		}
	}
	return ret;
}

string Translate(string Text, string &in SrcLang, string &in DstLang)
{
	string inputTrimmed = Text;
	inputTrimmed.Trim();
	if (inputTrimmed.empty()) return "";

	if (g_chat_url.empty())
	{
		string savedInput = HostLoadString("oai_server_input", "");
		string savedKey = HostLoadString("oai_api_key", "");
		if (!savedInput.empty()) ParseServerConfig(savedInput, savedKey);
		if (g_chat_url.empty()) LoadLocalIniFallback();
		if (g_chat_url.empty()) return "";
	}

	string cacheKey = SrcLang + "|" + DstLang + "|" + Text;
	string cached = "";
	if (g_cache.get(cacheKey, cached) && !cached.empty())
	{
		SrcLang = "UTF8";
		DstLang = "UTF8";
		return cached;
	}

	HostIncTimeOut(30 * 1000);

	if (g_model.empty())
	{
		AutoDetectModel();
	}

	string sysPrompt = "You are a professional subtitle translator. Translate only the current subtitle line";
	if (!SrcLang.empty()) sysPrompt += " from " + SrcLang;
	if (!DstLang.empty()) sysPrompt += " into natural " + DstLang;
	sysPrompt += ". Preserve line breaks, tone, and punctuation. Output ONLY the translated text with no quotes, notes, or explanations.";

	if (g_context.size() > 0)
	{
		sysPrompt += "\nPrevious dialogue context (for tone/pronoun consistency only, do NOT translate or repeat):";
		for (int i = 0, len = g_context.size(); i < len; i++)
		{
			sysPrompt += "\n- " + g_context[i];
		}
	}

	bool useNoThink = (g_disable_thinking && g_ctk_supported);
	string ret = SendChatCompletion(sysPrompt, Text, useNoThink);
	if (ret.empty() && useNoThink)
	{
		ret = SendChatCompletion(sysPrompt, Text, false);
		if (!ret.empty()) g_ctk_supported = false;
	}

	if (!ret.empty())
	{
		if (g_cache_count >= 2000)
		{
			ClearCache();
		}
		g_cache[cacheKey] = ret;
		g_cache_count++;
		PushContext(Text, ret);

		SrcLang = "UTF8";
		DstLang = "UTF8";
	}

	return ret;
}
