package io.github.alehandroid.zaprethub.ui;

import android.app.Activity;
import android.content.*;
import android.graphics.*;
import android.graphics.drawable.GradientDrawable;
import android.net.ConnectivityManager;
import android.net.NetworkCapabilities;
import android.os.Bundle;
import android.os.SystemClock;
import android.view.*;
import android.widget.*;
import java.net.*;
import java.time.LocalTime;
import java.time.format.DateTimeFormatter;
import java.util.ArrayList;
import java.util.concurrent.*;
import javax.net.ssl.HttpsURLConnection;
import javax.net.ssl.SSLException;

/** Same activity is used by the standalone preview and the full application. */
public final class DiagnosticsActivity extends Activity {
    private static final String[] NAMES={"ChatGPT","Discord","YouTube","Twitch","GitHub"};
    private static final String[] HOSTS={"chatgpt.com","discord.com","www.youtube.com","www.twitch.tv","github.com"};
    private final ExecutorService pool=Executors.newFixedThreadPool(5);
    private final ArrayList<String> events=new ArrayList<>();
    private final ArrayList<Integer> means=new ArrayList<>();
    private final Result[] results=new Result[5];
    private boolean light,busy,history,pro,renewing;
    private final ArrayList<Integer> successes=new ArrayList<>();
    private static final int EXPORT=501;
    private String pendingCsv;
    private int bg,card,chip,ink,muted,accent,warn;
    private String summary="Нет замеров";

    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        if(state!=null){
            light=state.getBoolean("light");
            pro=state.getBoolean("pro");
            renewing=state.getBoolean("renewing");
            successes.addAll(state.getIntegerArrayList("successes"));
            pendingCsv=state.getString("pendingCsv");
            history=state.getBoolean("history");
            events.addAll(state.getStringArrayList("events"));
            means.addAll(state.getIntegerArrayList("means"));
            summary=state.getString("summary");
            for(int i=0;i<5;i++) if(state.containsKey("text"+i))
                results[i]=new Result(state.getString("text"+i),state.getBoolean("ok"+i),-1);
        }
        render();
    }

    @Override protected void onSaveInstanceState(Bundle out){
        super.onSaveInstanceState(out);
        out.putBoolean("light",light);
        out.putBoolean("pro",pro);
        out.putBoolean("renewing",renewing);
        out.putIntegerArrayList("successes",new ArrayList<>(successes));
        out.putString("pendingCsv",pendingCsv);
        out.putBoolean("history",history);
        out.putStringArrayList("events",new ArrayList<>(events));
        out.putIntegerArrayList("means",new ArrayList<>(means));
        out.putString("summary",summary);
        for(int i=0;i<5;i++) if(results[i]!=null){
            out.putString("text"+i,results[i].text);
            out.putBoolean("ok"+i,results[i].ok);
        }
    }

    @Override protected void onDestroy(){
        pool.shutdownNow();
        super.onDestroy();
    }

    private int dp(int x){return Math.round(x*getResources().getDisplayMetrics().density);}
    private GradientDrawable shape(int color,int radius){
        GradientDrawable d=new GradientDrawable();
        d.setCornerRadius(dp(radius));
        d.setColor(color);
        return d;
    }
    private LinearLayout group(LinearLayout parent,boolean row,boolean panel){
        LinearLayout l=new LinearLayout(this);
        l.setOrientation(row?LinearLayout.HORIZONTAL:LinearLayout.VERTICAL);
        l.setGravity(Gravity.CENTER_VERTICAL);
        if(panel){
            l.setPadding(dp(16),dp(12),dp(16),dp(12));
            l.setBackground(shape(card,18));
        }
        if(parent!=null){
            LinearLayout.LayoutParams p=new LinearLayout.LayoutParams(-1,-2);
            p.topMargin=dp(panel?14:6);
            parent.addView(l,p);
        }
        return l;
    }
    private TextView label(LinearLayout parent,String text,int size,int color,boolean expand){
        TextView t=new TextView(this);
        t.setText(text);
        t.setTextSize(size);
        t.setTextColor(color);
        t.setPadding(0,dp(4),0,dp(4));
        if(size>=20) t.setTypeface(Typeface.DEFAULT_BOLD);
        parent.addView(t,new LinearLayout.LayoutParams(expand?0:-2,-2,expand?1:0));
        return t;
    }
    private void action(LinearLayout l,String text,boolean primary,Runnable callback){
        Button b=new Button(this);
        b.setAllCaps(false);
        b.setText(text);
        b.setTextSize(14);
        b.setTextColor(primary?0xff082625:ink);
        b.setBackground(shape(primary?0xff66e6cb:chip,12));
        b.setPadding(dp(10),dp(6),dp(10),dp(6));
        b.setMinHeight(dp(48));
        b.setOnClickListener(v->callback.run());
        LinearLayout.LayoutParams p=new LinearLayout.LayoutParams(0,-2,1);
        p.setMargins(dp(2),dp(4),dp(2),dp(4));
        l.addView(b,p);
    }

    private String connection(){
        try{
            ConnectivityManager cm=getSystemService(ConnectivityManager.class);
            NetworkCapabilities nc=cm.getNetworkCapabilities(cm.getActiveNetwork());
            if(nc==null) return "Нет активной сети";
            String route=nc.hasTransport(NetworkCapabilities.TRANSPORT_VPN)?"VPN активен":
                nc.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)?"Wi-Fi":"Сеть Android";
            return route+(cm.getDefaultProxy()==null?"   ·   Прокси не задан":"   ·   Задан прокси");
        }catch(RuntimeException e){return "Сеть не определена";}
    }

    private void render(){
        bg=light?0xffedf2f7:0xff0b1120;
        card=light?0xffffffff:0xff141f32;
        chip=light?0xffe4ecf4:0xff22334d;
        ink=light?0xff122339:0xfff2f6ff;
        muted=light?0xff455a73:0xffabc0d9;
        accent=light?0xff007563:0xff66e6cb;
        warn=light?0xffa34411:0xffffc086;
        ScrollView scroll=new ScrollView(this);
        scroll.setBackgroundColor(bg);
        scroll.setFitsSystemWindows(true);
        LinearLayout root=group(null,false,false);
        root.setPadding(dp(18),dp(16),dp(18),dp(26));
        scroll.addView(root);
        label(root,"ZAPRETHUB   /   2.0 PREVIEW 02",12,accent,false);
        label(root,history?"Журнал сеанса":"Доступность сервисов",24,ink,false);
        label(root,connection(),14,muted,false);
        LinearLayout nav=group(root,true,false);
        action(nav,history?"Обзор":"Журнал",false,()->{history=!history; render();});
        action(nav,light?"Тёмная тема":"Светлая тема",false,()->{light=!light; render();});
        if(history){
            if(events.isEmpty()) label(root,"Здесь появятся результаты проверок.",15,muted,false);
            for(String s:events) label(group(root,false,true),s,15,ink,false);
        }else{
            LinearLayout hero=group(root,false,true);
            label(hero,"ОТВЕТЫ HTTP 2xx",12,muted,false);
            label(hero,busy?"Проверяю…":summary,23,ink,false);
            label(hero,"Среднее время до ответа, мс   /   до 20 замеров",12,muted,false);
            hero.addView(new Plot(),-1,dp(74));
            LinearLayout list=group(root,false,true);
            for(int i=0;i<5;i++){
                LinearLayout row=group(list,true,false);
                Result r=results[i];
                label(row,NAMES[i],15,ink,true);
                label(row,busy?"…":r==null?"Нет данных":r.text,13,busy||r==null?muted:r.ok?accent:warn,false);
            }
            if(!busy) action(group(root,true,false),"Проверить все",true,this::check);
            label(root,"По одному HTTPS-запросу к каждому сайту через текущую сеть. Без перехода по ссылкам. Код 2xx не гарантирует работу приложения.",13,muted,false);
        }
        action(group(root,true,false),"Копировать отчёт",false,()->{
            String report="ZapretHub 2.0 Android\n"+connection()+"\n"+String.join("\n\n",events);
            getSystemService(ClipboardManager.class).setPrimaryClip(ClipData.newPlainText("ZapretHub",report));
            Toast.makeText(this,"Отчёт скопирован",Toast.LENGTH_SHORT).show();
        });
        if(getPackageName().endsWith(".mobilepreview")){
            LinearLayout offer=group(root,false,true);
            label(offer,"PRO   /   ДЕМО",12,accent,false);
            label(offer,"149 ₽ в месяц",22,ink,false);
            label(offer,"Тестовая цена. В плане — ежемесячные обновления проверок. Сейчас доступны сводка и CSV.",14,muted,false);
            if(!pro){
                action(group(offer,true,false),"Попробовать демо на этот сеанс",true,()->{
                    pro=true; renewing=true; render();
                });
                LinearLayout sponsor=group(root,false,true);
                label(sponsor,"ПРИМЕР РЕКЛАМЫ",12,accent,false);
                label(sponsor,"Здесь может быть партнёр проекта",17,ink,false);
                label(sponsor,"Демонстрация без трекеров и внешних ссылок.",13,muted,false);
            }else{
                label(offer,renewing?"Демо активно · продление включено":"Продление отменено · доступ до конца демопериода",14,accent,false);
                action(group(offer,true,false),renewing?"Отменить демопродление":"Возобновить демопродление",false,()->{
                    renewing=!renewing; render();
                });
                action(group(offer,true,false),"Завершить демопериод",false,()->{
                    pro=false; renewing=false; render();
                });
                int total=0;
                for(int n:successes) total+=n;
                label(offer,successes.isEmpty()?"Сводка появится после проверки":"За сеанс · HTTP 2xx: "+total+" из "+(5*successes.size()),16,ink,false);
                label(offer,"Экспорт среднего времени по последним 20 проверкам. Без адресов и идентификаторов.",14,muted,false);
                if(!means.isEmpty()&&!busy) action(group(offer,true,false),"Сохранить CSV",true,this::export);
            }
            label(offer,"Покупка не оформляется. Списаний нет.",13,muted,false);
        }
        setContentView(scroll);
    }

    private void export(){
        StringBuilder csv=new StringBuilder("sample,mean_ms\r\n");
        for(int i=0;i<means.size();i++){
            csv.append(i+1).append(',');
            if(means.get(i)>=0) csv.append(means.get(i));
            csv.append("\r\n");
        }
        pendingCsv=csv.toString();
        Intent save=new Intent(Intent.ACTION_CREATE_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE)
            .setType("text/csv").putExtra(Intent.EXTRA_TITLE,"ZapretHub.csv");
        try {startActivityForResult(save,EXPORT);}
        catch(ActivityNotFoundException e){
            pendingCsv=null;
            Toast.makeText(this,"Нет приложения для сохранения файла",Toast.LENGTH_LONG).show();
        }
    }

    @Override protected void onActivityResult(int request,int result,Intent data){
        super.onActivityResult(request,result,data);
        if(request!=EXPORT)return;
        String snapshot=pendingCsv;
        pendingCsv=null;
        if(result!=RESULT_OK||snapshot==null||data==null||data.getData()==null)return;
        Context app=getApplicationContext();
        android.net.Uri uri=data.getData();
        new Thread(()->{
            boolean saved=false;
            try(java.io.OutputStream out=app.getContentResolver().openOutputStream(uri,"wt")){
                if(out==null) throw new java.io.IOException();
                out.write(snapshot.getBytes(java.nio.charset.StandardCharsets.UTF_8));
                saved=true;
            }catch(java.io.IOException|RuntimeException e){saved=false;}
            String msg=saved?"CSV сохранён":"Ошибка сохранения CSV";
            runOnUiThread(()->Toast.makeText(app,msg,Toast.LENGTH_SHORT).show());
        },"csv-export").start();
    }

    private final class Plot extends View {
        private final Paint p=new Paint(Paint.ANTI_ALIAS_FLAG);
        Plot(){super(DiagnosticsActivity.this);}
        @Override protected void onDraw(Canvas c){
            p.setColor(chip);
            for(int y=9;y<=65;y+=28) c.drawLine(0,dp(y),getWidth(),dp(y),p);
            int max=1;
            for(int n:means) max=Math.max(max,n);
            float step=(getWidth()-dp(10))/19f,prev=-1;
            p.setColor(accent);
            p.setStrokeWidth(dp(2));
            for(int i=0;i<means.size();i++){
                int n=means.get(i);
                if(n<0){prev=-1;continue;}
                float x=dp(5)+i*step,y=dp(65)-dp(56)*(float)n/max;
                if(prev>=0)c.drawLine(x-step,prev,x,y,p);
                c.drawCircle(x,y,dp(4),p);
                prev=y;
            }
        }
    }

    private static final class Result {
        final String text;
        final boolean ok;
        final int ms;
        Result(String text,boolean ok,int ms){this.text=text; this.ok=ok; this.ms=ms;}
    }

    private static Result probe(String host){
        long start=SystemClock.elapsedRealtime();
        HttpsURLConnection c=null;
        String error;
        try{
            c=(HttpsURLConnection)new URL("https://"+host+"/").openConnection();
            c.setInstanceFollowRedirects(false);
            c.setUseCaches(false);
            c.setConnectTimeout(6000);
            c.setReadTimeout(6000);
            int code=c.getResponseCode();
            if(code<100)return new Result("Нет ответа",false,-1);
            int ms=(int)(SystemClock.elapsedRealtime()-start);
            return new Result("HTTP "+code+"  ·  "+ms+" мс",code/100==2,ms);
        }catch(UnknownHostException e){error="Ошибка DNS";}
        catch(SocketTimeoutException e){error="Тайм-аут";}
        catch(SSLException e){error="Ошибка TLS";}
        catch(ConnectException e){error="Ошибка подключения";}
        catch(Exception e){error="Ошибка HTTPS";}
        finally{if(c!=null)c.disconnect();}
        return new Result(error,false,-1);
    }

    private void check(){
        if(busy)return;
        busy=true;
        render();
        String route=connection();
        ArrayList<CompletableFuture<Result>> batch=new ArrayList<>();
        for(String host:HOSTS) batch.add(CompletableFuture.supplyAsync(()->probe(host),pool)
            .exceptionally(e->new Result("Нет данных",false,-1)));
        CompletableFuture.allOf(batch.toArray(new CompletableFuture<?>[0])).thenRun(()->runOnUiThread(()->{
            if(isDestroyed()||isFinishing())return;
            int ok=0,count=0,sum=0;
            StringBuilder details=new StringBuilder();
            for(int i=0;i<5;i++){
                Result r=results[i]=batch.get(i).join();
                if(r.ok)ok++;
                if(r.ms>=0){count++; sum+=r.ms;}
                details.append("\n").append(NAMES[i]).append("   ").append(r.text);
            }
            int mean=count==0?-1:Math.round((float)sum/count);
            summary=ok+" из 5   ·   "+(mean<0?"нет ответа":mean+" мс");
            means.add(mean);
            successes.add(ok);
            events.add(0,LocalTime.now().format(DateTimeFormatter.ofPattern("HH:mm:ss"))+"   "+summary+"\n"+route+details);
            if(means.size()>20){means.remove(0);successes.remove(0);events.remove(20);}
            busy=false;
            render();
        }));
    }
}
