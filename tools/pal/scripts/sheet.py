import glob,re,sys
from PIL import Image,ImageDraw
fs=sorted(glob.glob('sweep/shot_*.png'),key=lambda f:int(re.findall(r'\d+',f)[-1]))
W,H=234,176; cols=7; rows=(len(fs)+cols-1)//cols
sheet=Image.new('RGB',(cols*W,rows*H),'black'); d=ImageDraw.Draw(sheet)
for i,f in enumerate(fs):
    im=Image.open(f).crop((180,46,1117,749)).resize((W,H-0))
    x,y=(i%cols)*W,(i//cols)*H; sheet.paste(im,(x,y))
    d.rectangle((x,y,x+30,y+16),fill='black'); d.text((x+3,y+2),re.findall(r'\d+',f)[-1],fill='yellow')
sheet.save('sweep/sheet.png')
